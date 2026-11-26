using ShareCon.Core;

namespace ShareCon.Platform.Mac;

/// <summary>Quartz session event tap and event posting, isolated from transport and UI.</summary>
public sealed class MacInputAdapter : IInputPlatform, IDisposable
{
    private const long OwnEventMarker = 0x5348415245434F4E; // "SHARECON"
    private const ulong ShiftFlag = 1UL << 17;
    private const ulong ControlFlag = 1UL << 18;
    private const ulong OptionFlag = 1UL << 19;
    private const ulong CommandFlag = 1UL << 20;
    private const ulong EmergencyFlags = ShiftFlag | OptionFlag | CommandFlag;

    private const uint LeftDown = 1, LeftUp = 2, RightDown = 3, RightUp = 4;
    private const uint MouseMoved = 5, LeftDragged = 6, RightDragged = 7;
    private const uint KeyDown = 10, KeyUp = 11, FlagsChanged = 12;
    private const uint ScrollWheel = 22, OtherDown = 25, OtherUp = 26, OtherDragged = 27;

    private readonly object _captureGate = new();
    private readonly object _injectGate = new();
    private readonly HashSet<int> _capturedModifiers = [];
    private readonly HashSet<int> _injectedKeys = [];
    private readonly HashSet<int> _injectedButtons = [];
    private QuartzNative.TapCallback? _callbackRoot;
    private Action<InputEvent>? _onInput;
    private Thread? _captureThread;
    private IntPtr _runLoop;
    private IntPtr _tap;
    private int _remoteActive;
    private MacDisplayMap[] _displays = [];
    private QuartzNative.Point _cursor;
    private double _wheelRemainderX;
    private double _wheelRemainderY;

    public string PlatformId => "macos";
    public event Action? EmergencyRequested;

    public bool HasCapturePermission => OperatingSystem.IsMacOS() &&
        QuartzNative.CGPreflightListenEventAccess() && QuartzNative.AXIsProcessTrusted();

    public bool HasInjectPermission => OperatingSystem.IsMacOS() &&
        QuartzNative.CGPreflightPostEventAccess() && QuartzNative.AXIsProcessTrusted();

    public void RequestPermissions()
    {
        RequireMac();
        QuartzNative.CGRequestListenEventAccess();
        QuartzNative.CGRequestPostEventAccess();
        // The System Settings Accessibility pane must also trust this executable.
        // CGEventTapCreate will fail explicitly until that permission is granted.
    }

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        RequireMac();
        MacDisplayMap[] displays = ReadDisplays();
        Volatile.Write(ref _displays, displays);
        return displays.Select(d => d.Info).ToArray();
    }

    public void StartCapture(Action<InputEvent> onInput)
    {
        RequireMac();
        ArgumentNullException.ThrowIfNull(onInput);
        if (!HasCapturePermission)
            throw new UnauthorizedAccessException("macOS Input Monitoring and Accessibility permissions are required.");

        lock (_captureGate)
        {
            if (_captureThread is not null)
                throw new InvalidOperationException("Input capture is already running.");

            GetDisplays();
            _onInput = onInput;
            _callbackRoot = OnTap;
            var ready = new ManualResetEventSlim();
            Exception? startError = null;
            _captureThread = new Thread(() => CaptureLoop(ready, error => startError = error))
            {
                IsBackground = true,
                Name = "ShareCon macOS input tap"
            };
            _captureThread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(5)))
            {
                StopCapture();
                throw new TimeoutException("macOS input tap did not start.");
            }
            if (startError is not null)
            {
                _captureThread.Join();
                _captureThread = null;
                _onInput = null;
                _callbackRoot = null;
                throw new InvalidOperationException("Failed to start macOS input tap.", startError);
            }
        }
    }

    public void StopCapture()
    {
        Volatile.Write(ref _remoteActive, 0);
        Thread? thread;
        lock (_captureGate)
        {
            thread = _captureThread;
            IntPtr runLoop = Volatile.Read(ref _runLoop);
            if (runLoop != IntPtr.Zero)
                QuartzNative.CFRunLoopStop(runLoop);
        }
        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join(TimeSpan.FromSeconds(2));
        lock (_captureGate)
        {
            if (_captureThread == thread && (thread is null || !thread.IsAlive))
            {
                _captureThread = null;
                _onInput = null;
                _callbackRoot = null;
                _capturedModifiers.Clear();
            }
        }
    }

    public void SetRemoteActive(bool active) => Volatile.Write(ref _remoteActive, active ? 1 : 0);

    public void EmergencyReturn()
    {
        Volatile.Write(ref _remoteActive, 0);
        try { EmergencyRequested?.Invoke(); }
        catch { /* Never let a user callback unwind through Quartz. */ }
    }

    public void Inject(InputEvent input)
    {
        RequireMac();
        lock (_injectGate)
        {
            switch (input.Kind)
            {
                case InputKind.Move:
                    InjectMove(input.X, input.Y);
                    break;
                case InputKind.ButtonDown:
                    InjectButton(input.Code, true, input.X, input.Y);
                    break;
                case InputKind.ButtonUp:
                    InjectButton(input.Code, false, input.X, input.Y);
                    break;
                case InputKind.Wheel:
                    InjectWheel(input.DeltaX, input.DeltaY);
                    break;
                case InputKind.KeyDown:
                    InjectKey(input.Code, true);
                    break;
                case InputKind.KeyUp:
                    InjectKey(input.Code, false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(input), "Unsupported input event.");
            }
        }
    }

    public void ReleaseAll()
    {
        if (!OperatingSystem.IsMacOS()) return;
        lock (_injectGate)
        {
            foreach (int button in _injectedButtons.ToArray())
                InjectButton(button, false, double.NaN, double.NaN);
            foreach (int key in _injectedKeys.OrderBy(k => k is >= 0xE0 and <= 0xE7).ToArray())
                InjectKey(key, false);
            _wheelRemainderX = _wheelRemainderY = 0;
        }
    }

    public void Dispose()
    {
        ReleaseAll();
        StopCapture();
    }

    private void CaptureLoop(ManualResetEventSlim ready, Action<Exception> onError)
    {
        IntPtr tap = IntPtr.Zero, source = IntPtr.Zero, mode = IntPtr.Zero;
        IntPtr runLoop = IntPtr.Zero;
        bool started = false;
        try
        {
            ulong mask = Mask(MouseMoved, LeftDragged, RightDragged, OtherDragged,
                LeftDown, LeftUp, RightDown, RightUp, OtherDown, OtherUp,
                ScrollWheel, KeyDown, KeyUp, FlagsChanged);
            tap = QuartzNative.CGEventTapCreate(QuartzNative.SessionEventTap, 0, 0,
                mask, _callbackRoot!, IntPtr.Zero);
            if (tap == IntPtr.Zero)
                throw new UnauthorizedAccessException("CGEventTapCreate failed; check Input Monitoring and Accessibility.");

            source = QuartzNative.CFMachPortCreateRunLoopSource(IntPtr.Zero, tap, 0);
            mode = QuartzNative.CFStringCreateWithCString(IntPtr.Zero, "kCFRunLoopDefaultMode", QuartzNative.Utf8Encoding);
            if (source == IntPtr.Zero || mode == IntPtr.Zero)
                throw new InvalidOperationException("Core Foundation run loop setup failed.");
            runLoop = QuartzNative.CFRunLoopGetCurrent();
            QuartzNative.CFRunLoopAddSource(runLoop, source, mode);
            Volatile.Write(ref _runLoop, runLoop);
            Volatile.Write(ref _tap, tap);
            started = true;
            ready.Set();
            QuartzNative.CFRunLoopRun();
        }
        catch (Exception error)
        {
            if (!started)
            {
                onError(error);
                ready.Set();
            }
            else EmergencyReturn();
        }
        finally
        {
            Volatile.Write(ref _remoteActive, 0);
            Volatile.Write(ref _tap, IntPtr.Zero);
            Volatile.Write(ref _runLoop, IntPtr.Zero);
            if (runLoop != IntPtr.Zero && source != IntPtr.Zero && mode != IntPtr.Zero)
                QuartzNative.CFRunLoopRemoveSource(runLoop, source, mode);
            if (mode != IntPtr.Zero) QuartzNative.CFRelease(mode);
            if (source != IntPtr.Zero) QuartzNative.CFRelease(source);
            if (tap != IntPtr.Zero) QuartzNative.CFRelease(tap);
        }
    }

    private IntPtr OnTap(IntPtr proxy, uint type, IntPtr eventRef, IntPtr userInfo)
    {
        if (type is QuartzNative.TapDisabledByTimeout or QuartzNative.TapDisabledByUserInput)
        {
            EmergencyReturn();
            IntPtr tap = Volatile.Read(ref _tap);
            if (tap != IntPtr.Zero) QuartzNative.CGEventTapEnable(tap, true);
            return eventRef;
        }
        if (eventRef == IntPtr.Zero) return eventRef;
        try
        {
            if (QuartzNative.CGEventGetIntegerValueField(eventRef, QuartzNative.SourceUserData) == OwnEventMarker)
                return eventRef;

            if (type == KeyDown && QuartzNative.CGEventGetIntegerValueField(eventRef, QuartzNative.KeyboardKeycode) == 53 &&
                (QuartzNative.CGEventGetFlags(eventRef) & EmergencyFlags) == EmergencyFlags)
            {
                EmergencyReturn();
                return IntPtr.Zero;
            }

            if (TryTranslate(type, eventRef, out InputEvent input))
                _onInput?.Invoke(input);
            return Volatile.Read(ref _remoteActive) != 0 ? IntPtr.Zero : eventRef;
        }
        catch
        {
            EmergencyReturn();
            return eventRef;
        }
    }

    private bool TryTranslate(uint type, IntPtr eventRef, out InputEvent input)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        QuartzNative.Point location = QuartzNative.CGEventGetLocation(eventRef);
        (double x, double y, double sx, double sy) = QuartzToPixels(location);
        input = default;
        switch (type)
        {
            case MouseMoved or LeftDragged or RightDragged or OtherDragged:
                input = new(InputKind.Move, x, y,
                    QuartzNative.CGEventGetIntegerValueField(eventRef, QuartzNative.MouseDeltaX) * sx,
                    QuartzNative.CGEventGetIntegerValueField(eventRef, QuartzNative.MouseDeltaY) * sy, 0, now);
                return true;
            case LeftDown or LeftUp or RightDown or RightUp or OtherDown or OtherUp:
                int button = type is LeftDown or LeftUp ? 1 : type is RightDown or RightUp ? 2 :
                    (int)QuartzNative.CGEventGetIntegerValueField(eventRef, QuartzNative.MouseButtonNumber) + 1;
                if (button is < 1 or > 5) return false;
                input = new(type is LeftDown or RightDown or OtherDown ? InputKind.ButtonDown : InputKind.ButtonUp,
                    x, y, 0, 0, button, now);
                return true;
            case ScrollWheel:
                input = new(InputKind.Wheel, x, y,
                    QuartzNative.CGEventGetDoubleValueField(eventRef, QuartzNative.ScrollFixedDeltaX),
                    QuartzNative.CGEventGetDoubleValueField(eventRef, QuartzNative.ScrollFixedDeltaY), 0, now);
                return true;
            case KeyDown or KeyUp or FlagsChanged:
                int virtualKey = (int)QuartzNative.CGEventGetIntegerValueField(eventRef, QuartzNative.KeyboardKeycode);
                if (!MacKeyMap.TryGetHid(virtualKey, out int hid)) return false;
                bool down;
                if (type == FlagsChanged)
                {
                    down = !_capturedModifiers.Contains(hid);
                    if (down) _capturedModifiers.Add(hid);
                    else _capturedModifiers.Remove(hid);
                }
                else down = type == KeyDown;
                input = new(down ? InputKind.KeyDown : InputKind.KeyUp, x, y, 0, 0, hid, now);
                return true;
            default:
                return false;
        }
    }

    private void InjectMove(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        _cursor = PixelsToQuartz(x, y);
        uint type = _injectedButtons.Contains(1) ? LeftDragged :
            _injectedButtons.Contains(2) ? RightDragged :
            _injectedButtons.Count > 0 ? OtherDragged : MouseMoved;
        uint button = _injectedButtons.Contains(1) ? 0u : _injectedButtons.Contains(2) ? 1u :
            (uint)Math.Max(2, _injectedButtons.FirstOrDefault() - 1);
        PostMouse(type, button);
    }

    private void InjectButton(int button, bool down, double x, double y)
    {
        if (button is < 1 or > 5) return;
        if (double.IsFinite(x) && double.IsFinite(y))
            _cursor = PixelsToQuartz(x, y);
        if (down) _injectedButtons.Add(button);
        else if (!_injectedButtons.Remove(button)) return;

        uint type = button switch
        {
            1 => down ? LeftDown : LeftUp,
            2 => down ? RightDown : RightUp,
            _ => down ? OtherDown : OtherUp
        };
        PostMouse(type, (uint)(button - 1));
    }

    private void InjectWheel(double dx, double dy)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return;
        _wheelRemainderX += dx;
        _wheelRemainderY += dy;
        int wholeX = (int)Math.Truncate(_wheelRemainderX);
        int wholeY = (int)Math.Truncate(_wheelRemainderY);
        _wheelRemainderX -= wholeX;
        _wheelRemainderY -= wholeY;
        if (wholeX == 0 && wholeY == 0) return;
        IntPtr eventRef = QuartzNative.CGEventCreateScrollWheelEvent2(IntPtr.Zero, 1, 2,
            wholeY, wholeX, 0);
        Post(eventRef);
    }

    private void InjectKey(int hid, bool down)
    {
        if (!MacKeyMap.TryGetMac(hid, out ushort virtualKey)) return;
        if (down) _injectedKeys.Add(hid);
        else if (!_injectedKeys.Remove(hid)) return;
        IntPtr eventRef = QuartzNative.CGEventCreateKeyboardEvent(IntPtr.Zero, virtualKey, down);
        Post(eventRef);
    }

    private void PostMouse(uint type, uint button)
    {
        IntPtr eventRef = QuartzNative.CGEventCreateMouseEvent(IntPtr.Zero, type, _cursor, button);
        Post(eventRef);
    }

    private void Post(IntPtr eventRef)
    {
        if (eventRef == IntPtr.Zero)
            throw new InvalidOperationException("Core Graphics could not create an input event.");
        try
        {
            QuartzNative.CGEventSetIntegerValueField(eventRef, QuartzNative.SourceUserData, OwnEventMarker);
            QuartzNative.CGEventSetFlags(eventRef, InjectedFlags());
            QuartzNative.CGEventPost(QuartzNative.SessionEventTap, eventRef);
        }
        finally { QuartzNative.CFRelease(eventRef); }
    }

    private ulong InjectedFlags()
    {
        ulong flags = 0;
        if (_injectedKeys.Contains(0xE1) || _injectedKeys.Contains(0xE5)) flags |= ShiftFlag;
        if (_injectedKeys.Contains(0xE0) || _injectedKeys.Contains(0xE4)) flags |= ControlFlag;
        if (_injectedKeys.Contains(0xE2) || _injectedKeys.Contains(0xE6)) flags |= OptionFlag;
        if (_injectedKeys.Contains(0xE3) || _injectedKeys.Contains(0xE7)) flags |= CommandFlag;
        return flags;
    }

    private (double X, double Y, double ScaleX, double ScaleY) QuartzToPixels(QuartzNative.Point p)
    {
        MacDisplayMap[] displays = Volatile.Read(ref _displays);
        MacDisplayMap? match = FindByQuartz(displays, p);
        if (match is null) return (p.X, p.Y, 1, 1);
        return (match.Info.X + (p.X - match.LogicalX) * match.ScaleX,
            match.Info.Y + (p.Y - match.LogicalY) * match.ScaleY,
            match.ScaleX, match.ScaleY);
    }

    private QuartzNative.Point PixelsToQuartz(double x, double y)
    {
        MacDisplayMap[] displays = Volatile.Read(ref _displays);
        MacDisplayMap? match = FindByPixels(displays, x, y);
        if (match is null) return new(x, y);
        return new(match.LogicalX + (x - match.Info.X) / match.ScaleX,
            match.LogicalY + (y - match.Info.Y) / match.ScaleY);
    }

    private static MacDisplayMap? FindByQuartz(MacDisplayMap[] displays, QuartzNative.Point p) =>
        displays.FirstOrDefault(d => p.X >= d.LogicalX && p.X < d.LogicalX + d.LogicalWidth &&
            p.Y >= d.LogicalY && p.Y < d.LogicalY + d.LogicalHeight)
        ?? displays.OrderBy(d => DistanceSquared(p.X, p.Y, d.LogicalX, d.LogicalY,
            d.LogicalWidth, d.LogicalHeight)).FirstOrDefault();

    private static MacDisplayMap? FindByPixels(MacDisplayMap[] displays, double x, double y) =>
        displays.FirstOrDefault(d => x >= d.Info.X && x < d.Info.X + d.Info.Width &&
            y >= d.Info.Y && y < d.Info.Y + d.Info.Height)
        ?? displays.OrderBy(d => DistanceSquared(x, y, d.Info.X, d.Info.Y,
            d.Info.Width, d.Info.Height)).FirstOrDefault();

    private static double DistanceSquared(double x, double y, double left, double top, double width, double height)
    {
        double dx = Math.Max(left - x, Math.Max(0, x - left - width));
        double dy = Math.Max(top - y, Math.Max(0, y - top - height));
        return dx * dx + dy * dy;
    }

    private static MacDisplayMap[] ReadDisplays()
    {
        uint[] ids = new uint[32];
        int error = QuartzNative.CGGetActiveDisplayList((uint)ids.Length, ids, out uint count);
        if (error != 0 || count == 0)
            throw new InvalidOperationException($"CGGetActiveDisplayList failed ({error}).");

        var raw = new List<(uint Id, double X, double Y, double W, double H, int PW, int PH)>();
        foreach (uint id in ids.Take((int)count))
        {
            QuartzNative.Rect r = QuartzNative.CGDisplayBounds(id);
            int pw = checked((int)QuartzNative.CGDisplayPixelsWide(id));
            int ph = checked((int)QuartzNative.CGDisplayPixelsHigh(id));
            if (r.Size.Width > 0 && r.Size.Height > 0 && pw > 0 && ph > 0)
                raw.Add((id, r.Origin.X, r.Origin.Y, r.Size.Width, r.Size.Height, pw, ph));
        }
        if (raw.Count == 0) throw new InvalidOperationException("No active display has valid dimensions.");

        double mainScale = raw[0].PW / raw[0].W;
        return raw.Select(d =>
        {
            double sx = d.PW / d.W, sy = d.PH / d.H;
            double x = AxisOrigin(d.X, raw, horizontal: true, mainScale);
            double y = AxisOrigin(d.Y, raw, horizontal: false, mainScale);
            var info = new DisplayInfo(d.Id.ToString(), x, y, d.PW, d.PH, sx, d.PW, d.PH);
            return new MacDisplayMap(info, d.X, d.Y, d.W, d.H, sx, sy);
        }).ToArray();
    }

    private static double AxisOrigin(double coordinate,
        List<(uint Id, double X, double Y, double W, double H, int PW, int PH)> displays,
        bool horizontal, double fallbackScale)
    {
        if (coordinate == 0) return 0;
        double lower = Math.Min(0, coordinate), upper = Math.Max(0, coordinate);
        double[] boundaries = displays.SelectMany(d => horizontal ? new[] { d.X, d.X + d.W } :
                new[] { d.Y, d.Y + d.H })
            .Where(v => v > lower && v < upper)
            .Append(lower).Append(upper).Distinct().Order().ToArray();
        double result = 0;
        for (int i = 1; i < boundaries.Length; i++)
        {
            double midpoint = (boundaries[i - 1] + boundaries[i]) / 2;
            double scale = displays.Where(d => horizontal ?
                    midpoint >= d.X && midpoint < d.X + d.W :
                    midpoint >= d.Y && midpoint < d.Y + d.H)
                .Select(d => horizontal ? d.PW / d.W : d.PH / d.H)
                .DefaultIfEmpty(fallbackScale).Max();
            result += (boundaries[i] - boundaries[i - 1]) * scale;
        }
        return coordinate < 0 ? -result : result;
    }

    private static ulong Mask(params uint[] types)
    {
        ulong mask = 0;
        foreach (uint type in types) mask |= 1UL << (int)type;
        return mask;
    }

    private static void RequireMac()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("This adapter requires macOS.");
    }

    private sealed record MacDisplayMap(DisplayInfo Info, double LogicalX, double LogicalY,
        double LogicalWidth, double LogicalHeight, double ScaleX, double ScaleY);
}
