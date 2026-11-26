using System.Diagnostics;
using System.Runtime.InteropServices;
using ShareCon.Core;

namespace ShareCon.Platform.Windows;

/// <summary>Windows low level hooks and SendInput. Hooks run on a dedicated message thread.</summary>
public sealed class WindowsInputAdapter : IInputPlatform, IDisposable
{
    private const int WhKeyboardLl = 13, WhMouseLl = 14, WmQuit = 0x12;
    private const int WmMouseMove = 0x200, WmLButtonDown = 0x201, WmLButtonUp = 0x202;
    private const int WmRButtonDown = 0x204, WmRButtonUp = 0x205, WmMButtonDown = 0x207, WmMButtonUp = 0x208;
    private const int WmMouseWheel = 0x20A, WmXButtonDown = 0x20B, WmXButtonUp = 0x20C, WmMouseHWheel = 0x20E;
    private const int WmKeyDown = 0x100, WmKeyUp = 0x101, WmSysKeyDown = 0x104, WmSysKeyUp = 0x105;
    private const uint LlkhfExtended = 1, LlkhfInjected = 0x10, LlmfhInjected = 1;
    private const uint MouseInput = 0, KeyboardInput = 1;
    private const uint Move = 1, LeftDown = 2, LeftUp = 4, RightDown = 8, RightUp = 16;
    private const uint MiddleDown = 32, MiddleUp = 64, XDown = 128, XUp = 256;
    private const uint Wheel = 0x800, HWheel = 0x1000, VirtualDesk = 0x4000, Absolute = 0x8000;
    private const uint KeyUp = 2, ScanCode = 8, ExtendedKey = 1;
    private const int SmXVirtual = 76, SmYVirtual = 77, SmCxVirtual = 78, SmCyVirtual = 79;
    private readonly object _pressedLock = new();
    private readonly object _modeLock = new();
    private readonly object _inboundCursorLock = new();
    private readonly HashSet<int> _pressedKeys = [];
    private readonly HashSet<int> _pressedButtons = [];
    private readonly HashSet<int> _physicalKeys = [];
    private readonly HashSet<int> _physicalButtons = [];
    private Thread? _hookThread;
    private uint _threadId;
    private IntPtr _mouseHook, _keyHook;
    private HookProc? _mouseProc, _keyProc;
    private Action<InputEvent>? _onInput;
    private int _remoteActive;
    private int _inboundActive;
    private int _emergencyModifiers;
    private int _disposed;
    private int _anchorX, _anchorY, _lastX, _lastY;
    private int _warpPending;
    private int _inboundX, _inboundY, _inboundWarpPending;
    private string? _runtimeError;
    private readonly long _unixBase = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly long _monotonicBase = Stopwatch.GetTimestamp();

    public WindowsInputAdapter()
    {
        // Must be called before creating windows or querying coordinates.
        SetProcessDpiAwarenessContext(new IntPtr(-4));
    }

    public string PlatformId => "windows";
    public string? RuntimeError => Volatile.Read(ref _runtimeError);
    public bool HasCapturePermission => Environment.UserInteractive && GetPhysicalCursorPos(out _);
    public bool HasInjectPermission
    {
        get
        {
            if (!HasCapturePermission) return false;
            // Use a valid zero-distance move. An all-zero mouse INPUT has no
            // documented action and can make a usable receiver look unavailable.
            var probe = new Input { Type = MouseInput,
                Data = new InputUnion { Mouse = new MouseInputData { Flags = Move } } };
            return SendInput(1, [probe], Marshal.SizeOf<Input>()) == 1;
        }
    }
    public event Action? EmergencyRequested;
    public void RequestPermissions() { }

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var result = new List<DisplayInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return true;
            var width = info.Monitor.Right - info.Monitor.Left;
            var height = info.Monitor.Bottom - info.Monitor.Top;
            double scale = 1;
            try { if (GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0) scale = dpiX / 96.0; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            result.Add(new DisplayInfo(info.Device.TrimEnd('\0'), info.Monitor.Left, info.Monitor.Top,
                width, height, scale, width, height));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public void StartCapture(Action<InputEvent> onInput)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_hookThread is not null) throw new InvalidOperationException("Capture already started");
        _onInput = onInput;
        using var ready = new ManualResetEventSlim();
        Exception? failure = null;
        _hookThread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // Create this thread's message queue before ready.Set.
            _mouseProc = MouseCallback;
            _keyProc = KeyCallback;
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, IntPtr.Zero, 0);
            _keyHook = SetWindowsHookEx(WhKeyboardLl, _keyProc, IntPtr.Zero, 0);
            if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero)
                failure = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot install global input hooks");
            ready.Set();
            if (failure is null)
            {
                while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
            }
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
            _mouseHook = _keyHook = IntPtr.Zero;
        }) { IsBackground = true, Name = "ShareCon Windows input hooks" };
        _hookThread.Start();
        ready.Wait();
        if (failure is not null) { _hookThread.Join(); _hookThread = null; throw failure; }
    }

    public void StopCapture()
    {
        if (_hookThread is null) return;
        SetRemoteActive(false);
        SetInboundControlActive(false);
        if (!PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot stop input hook thread");
        if (!_hookThread.Join(TimeSpan.FromSeconds(2)))
            throw new TimeoutException("Input hook thread did not stop in time");
        _hookThread = null;
        _onInput = null;
    }

    public void SetRemoteActive(bool value)
    {
        lock (_modeLock)
        {
            bool oldSuppressed = CaptureSuppressed;
            if ((Volatile.Read(ref _remoteActive) != 0) == value) return;
            Volatile.Write(ref _remoteActive, value ? 1 : 0);
            if (value)
            {
                _anchorX = GetSystemMetrics(SmXVirtual) + GetSystemMetrics(SmCxVirtual) / 2;
                _anchorY = GetSystemMetrics(SmYVirtual) + GetSystemMetrics(SmCyVirtual) / 2;
                Volatile.Write(ref _warpPending, 1);
                if (!SetPhysicalCursorPos(_anchorX, _anchorY))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot anchor local cursor");
            }
            else Volatile.Write(ref _warpPending, 0);
            if (oldSuppressed != CaptureSuppressed) BalancePhysicalState(restoring: !CaptureSuppressed);
        }
    }

    public void SetInboundControlActive(bool value)
    {
        lock (_modeLock)
        {
            bool oldSuppressed = CaptureSuppressed;
            if ((Volatile.Read(ref _inboundActive) != 0) == value) return;
            if (value)
            {
                if (!GetPhysicalCursorPos(out var point))
                {
                    int error = Marshal.GetLastWin32Error();
                    string message = $"Windows 无法读取鼠标位置 (Win32 {error})；已取消远端控制";
                    Volatile.Write(ref _runtimeError, message);
                    throw new System.ComponentModel.Win32Exception(error, message);
                }
                Volatile.Write(ref _runtimeError, null);
                lock (_inboundCursorLock)
                {
                    _inboundX = point.X;
                    _inboundY = point.Y;
                }
            }
            Volatile.Write(ref _inboundActive, value ? 1 : 0);
            if (!value) Volatile.Write(ref _inboundWarpPending, 0);
            if (oldSuppressed != CaptureSuppressed) BalancePhysicalState(restoring: !CaptureSuppressed);
        }
    }

    private bool CaptureSuppressed => Volatile.Read(ref _remoteActive) != 0 ||
        Volatile.Read(ref _inboundActive) != 0;

    private void BalancePhysicalState(bool restoring)
    {
        // Balance physical presses while their subsequent up/down events are swallowed.
        lock (_pressedLock)
        {
            foreach (var key in _physicalKeys) SendKeyRaw(key, restoring);
            foreach (var button in _physicalButtons) SendButtonRaw(button, restoring);
        }
    }

    private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return CallNextHookEx(_mouseHook, code, wParam, lParam);
        var data = Marshal.PtrToStructure<MsllHookStruct>(lParam);
        if ((data.Flags & LlmfhInjected) != 0) return CallNextHookEx(_mouseHook, code, wParam, lParam);
        var message = wParam.ToInt32();
        bool wasRemote = Volatile.Read(ref _remoteActive) != 0;
        bool wasSuppressed = CaptureSuppressed;
        if (message == WmMouseMove && Volatile.Read(ref _inboundWarpPending) != 0 &&
            Volatile.Read(ref _inboundActive) != 0 &&
            data.Point.X == Volatile.Read(ref _inboundX) &&
            data.Point.Y == Volatile.Read(ref _inboundY))
        {
            Volatile.Write(ref _inboundWarpPending, 0);
            return CallNextHookEx(_mouseHook, code, wParam, lParam);
        }
        if (message == WmMouseMove && Volatile.Read(ref _warpPending) != 0)
        {
            Volatile.Write(ref _warpPending, 0);
            if (data.Point.X == _anchorX && data.Point.Y == _anchorY)
                return wasSuppressed ? new IntPtr(1) : CallNextHookEx(_mouseHook, code, wParam, lParam);
        }
        if (message is WmLButtonDown or WmLButtonUp or WmRButtonDown or WmRButtonUp or
            WmMButtonDown or WmMButtonUp or WmXButtonDown or WmXButtonUp)
        {
            var button = message switch
            {
                WmLButtonDown or WmLButtonUp => 1,
                WmRButtonDown or WmRButtonUp => 2,
                WmMButtonDown or WmMButtonUp => 3,
                _ => ((data.MouseData >> 16) & 0xffff) == 1 ? 4 : 5
            };
            lock (_pressedLock)
            {
                if (message is WmLButtonDown or WmRButtonDown or WmMButtonDown or WmXButtonDown) _physicalButtons.Add(button);
                else _physicalButtons.Remove(button);
            }
        }
        var dx = data.Point.X - (wasRemote ? _anchorX : _lastX);
        var dy = data.Point.Y - (wasRemote ? _anchorY : _lastY);
        InputEvent? input = message switch
        {
            WmMouseMove => New(InputKind.Move, data.Point.X, data.Point.Y, dx, dy),
            WmLButtonDown => New(InputKind.ButtonDown, code: 1),
            WmLButtonUp => New(InputKind.ButtonUp, code: 1),
            WmRButtonDown => New(InputKind.ButtonDown, code: 2),
            WmRButtonUp => New(InputKind.ButtonUp, code: 2),
            WmMButtonDown => New(InputKind.ButtonDown, code: 3),
            WmMButtonUp => New(InputKind.ButtonUp, code: 3),
            WmXButtonDown => New(InputKind.ButtonDown, code: ((data.MouseData >> 16) & 0xffff) == 1 ? 4 : 5),
            WmXButtonUp => New(InputKind.ButtonUp, code: ((data.MouseData >> 16) & 0xffff) == 1 ? 4 : 5),
            WmMouseWheel => New(InputKind.Wheel, dx: 0, dy: (short)(data.MouseData >> 16) / 120.0),
            WmMouseHWheel => New(InputKind.Wheel, dx: (short)(data.MouseData >> 16) / 120.0),
            _ => null
        };
        if (message == WmMouseMove && !wasRemote)
        { _lastX = data.Point.X; _lastY = data.Point.Y; }
        if (input is { } e) SafeDispatch(e);
        int inboundWarpError = -1;
        if (message == WmMouseMove && Volatile.Read(ref _inboundActive) != 0)
        {
            lock (_inboundCursorLock)
            {
                if (data.Point.X != _inboundX || data.Point.Y != _inboundY)
                {
                    Volatile.Write(ref _inboundWarpPending, 1);
                    if (!SetPhysicalCursorPos(_inboundX, _inboundY))
                    {
                        inboundWarpError = Marshal.GetLastWin32Error();
                        Volatile.Write(ref _inboundWarpPending, 0);
                    }
                }
            }
        }
        if (inboundWarpError >= 0)
        {
            Volatile.Write(ref _runtimeError,
                $"Windows 无法固定本机鼠标位置 (Win32 {inboundWarpError})；已执行紧急切回");
            // Leave the hook callback with physical input unsuppressed even if
            // balancing a held key fails. The service closes the owner session.
            try { SetRemoteActive(false); } catch { }
            try { SetInboundControlActive(false); } catch { }
            try { EmergencyRequested?.Invoke(); } catch { }
        }
        // An event that returned from remote control must not reach Windows after
        // ShareCon has injected its edge position, or it can move the cursor back
        // to the local center anchor.
        return wasSuppressed || CaptureSuppressed
            ? new IntPtr(1) : CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private IntPtr KeyCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return CallNextHookEx(_keyHook, code, wParam, lParam);
        var data = Marshal.PtrToStructure<KbdllHookStruct>(lParam);
        if ((data.Flags & LlkhfInjected) != 0) return CallNextHookEx(_keyHook, code, wParam, lParam);
        bool wasSuppressed = CaptureSuppressed;
        var message = wParam.ToInt32();
        var down = message == WmKeyDown || message == WmSysKeyDown;
        if (!down && message != WmKeyUp && message != WmSysKeyUp)
            return CallNextHookEx(_keyHook, code, wParam, lParam);
        var scan = (int)data.ScanCode | (((data.Flags & LlkhfExtended) != 0) ? 0x100 : 0);
        if (!ScanToHid.TryGetValue(scan, out var hid))
            return wasSuppressed || CaptureSuppressed ? new IntPtr(1) : CallNextHookEx(_keyHook, code, wParam, lParam);
        lock (_pressedLock)
        {
            if (down) _physicalKeys.Add(hid);
            else _physicalKeys.Remove(hid);
        }
        if (hid is 0xE0 or 0xE4) SetModifier(1, down);
        if (hid is 0xE1 or 0xE5) SetModifier(2, down);
        if (hid is 0xE2 or 0xE6) SetModifier(4, down);
        if (down && hid == 0x45 && (_emergencyModifiers & 7) == 7)
        {
            SetRemoteActive(false);
            SetInboundControlActive(false);
            EmergencyRequested?.Invoke();
            return new IntPtr(1);
        }
        SafeDispatch(New(down ? InputKind.KeyDown : InputKind.KeyUp, code: hid));
        return wasSuppressed || CaptureSuppressed ? new IntPtr(1) : CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    private void SetModifier(int bit, bool down)
    {
        if (down) _emergencyModifiers |= bit;
        else _emergencyModifiers &= ~bit;
    }

    private void SafeDispatch(InputEvent input)
    {
        try { _onInput?.Invoke(input); }
        catch { SetRemoteActive(false); SetInboundControlActive(false); EmergencyRequested?.Invoke(); }
    }

    private InputEvent New(InputKind kind, double x = 0, double y = 0, double dx = 0, double dy = 0, int code = 0)
        => new(kind, x, y, dx, dy, code,
            _unixBase + (long)((Stopwatch.GetTimestamp() - _monotonicBase) * 1000.0 / Stopwatch.Frequency));

    public void Inject(InputEvent input)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        switch (input.Kind)
        {
            case InputKind.Move:
                if (Volatile.Read(ref _inboundActive) != 0)
                {
                    lock (_inboundCursorLock)
                    {
                        _inboundX = (int)Math.Round(input.X);
                        _inboundY = (int)Math.Round(input.Y);
                        SendMousePosition(input.X, input.Y);
                    }
                }
                else SendMousePosition(input.X, input.Y);
                break;
            case InputKind.Wheel:
                if (input.DeltaY != 0) SendMouse(Wheel, (uint)(int)Math.Round(input.DeltaY * 120));
                if (input.DeltaX != 0) SendMouse(HWheel, (uint)(int)Math.Round(input.DeltaX * 120));
                break;
            case InputKind.ButtonDown:
            case InputKind.ButtonUp:
                SendButton(input.Code, input.Kind == InputKind.ButtonDown);
                break;
            case InputKind.KeyDown:
            case InputKind.KeyUp:
                SendKey(input.Code, input.Kind == InputKind.KeyDown);
                break;
        }
    }

    private static void SendMousePosition(double x, double y)
    {
        var left = GetSystemMetrics(SmXVirtual);
        var top = GetSystemMetrics(SmYVirtual);
        var width = Math.Max(2, GetSystemMetrics(SmCxVirtual));
        var height = Math.Max(2, GetSystemMetrics(SmCyVirtual));
        var input = new Input
        {
            Type = MouseInput,
            Data = new InputUnion { Mouse = new MouseInputData
            {
                X = (int)Math.Clamp(Math.Round((x - left) * 65535 / (width - 1)), 0, 65535),
                Y = (int)Math.Clamp(Math.Round((y - top) * 65535 / (height - 1)), 0, 65535),
                Flags = Move | Absolute | VirtualDesk
            } }
        };
        Send(input);
    }

    private static void SendMouse(uint flags, uint data = 0) => Send(new Input { Type = MouseInput,
        Data = new InputUnion { Mouse = new MouseInputData { Flags = flags, MouseData = data } } });

    private void SendButton(int button, bool down)
    {
        SendButtonRaw(button, down);
        lock (_pressedLock)
        {
            if (down) _pressedButtons.Add(button);
            else _pressedButtons.Remove(button);
        }
    }

    private static void SendButtonRaw(int button, bool down)
    {
        uint flags = button switch
        {
            1 => down ? LeftDown : LeftUp,
            2 => down ? RightDown : RightUp,
            3 => down ? MiddleDown : MiddleUp,
            4 or 5 => down ? XDown : XUp,
            _ => 0u
        };
        if (flags == 0) return;
        SendMouse(flags, button == 4 ? 1u : button == 5 ? 2u : 0u);
    }

    private void SendKey(int hid, bool down)
    {
        SendKeyRaw(hid, down);
        lock (_pressedLock)
        {
            if (down) _pressedKeys.Add(hid);
            else _pressedKeys.Remove(hid);
        }
    }

    private static void SendKeyRaw(int hid, bool down)
    {
        if (!HidToScan.TryGetValue(hid, out var scan)) return;
        Send(new Input { Type = KeyboardInput, Data = new InputUnion { Keyboard = new KeyboardInputData
        {
            Scan = (ushort)(scan & 0xff), Flags = ScanCode | (down ? 0u : KeyUp) | ((scan & 0x100) != 0 ? ExtendedKey : 0u)
        } } });
    }

    public void ReleaseAll()
    {
        int[] keys, buttons;
        lock (_pressedLock)
        {
            keys = [.. _pressedKeys];
            buttons = [.. _pressedButtons];
        }
        foreach (var key in keys) SendKey(key, false);
        foreach (var button in buttons) SendButton(button, false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        SetRemoteActive(false);
        SetInboundControlActive(false);
        StopCapture();
        ReleaseAll();
    }

    private static void Send(Input input)
    {
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed");
    }

    private static readonly Dictionary<int, int> ScanToHid = BuildScanToHid();
    private static readonly Dictionary<int, int> HidToScan = ScanToHid.ToDictionary(x => x.Value, x => x.Key);
    private static Dictionary<int, int> BuildScanToHid()
    {
        var d = new Dictionary<int, int>();
        int[] letters = [0x1e,0x30,0x2e,0x20,0x12,0x21,0x22,0x23,0x17,0x24,0x25,0x26,0x32,0x31,0x18,0x19,0x10,0x13,0x1f,0x14,0x16,0x2f,0x11,0x2d,0x15,0x2c];
        for (var i = 0; i < letters.Length; i++) d[letters[i]] = 0x04 + i;
        for (var i = 0; i < 10; i++) d[i == 9 ? 0x0b : 0x02 + i] = 0x1e + i;
        (int scan, int hid)[] other = [
            (0x1c,0x28),(0x01,0x29),(0x0e,0x2a),(0x0f,0x2b),(0x39,0x2c),
            (0x0c,0x2d),(0x0d,0x2e),(0x1a,0x2f),(0x1b,0x30),(0x2b,0x31),
            (0x27,0x33),(0x28,0x34),(0x29,0x35),(0x33,0x36),(0x34,0x37),(0x35,0x38),
            (0x3a,0x39),(0x57,0x44),(0x58,0x45),(0x137,0x46),(0x46,0x47),(0x45,0x53),
            (0x152,0x49),(0x147,0x4a),(0x149,0x4b),(0x153,0x4c),(0x14f,0x4d),(0x151,0x4e),
            (0x14d,0x4f),(0x14b,0x50),(0x150,0x51),(0x148,0x52),
            (0x135,0x54),(0x37,0x55),(0x4a,0x56),(0x4e,0x57),(0x11c,0x58),
            (0x4f,0x59),(0x50,0x5a),(0x51,0x5b),(0x4b,0x5c),(0x4c,0x5d),(0x4d,0x5e),
            (0x47,0x5f),(0x48,0x60),(0x49,0x61),(0x52,0x62),(0x53,0x63),
            (0x1d,0xe0),(0x2a,0xe1),(0x38,0xe2),(0x15b,0xe3),
            (0x11d,0xe4),(0x36,0xe5),(0x138,0xe6),(0x15c,0xe7)
        ];
        foreach (var (scan, hid) in other) d[scan] = hid;
        for (var i = 0; i < 10; i++) d[0x3b + i] = 0x3a + i;
        return d;
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct MonitorInfo
    {
        public int Size; public Rect Monitor; public Rect Work; public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MsllHookStruct
    { public Point Point; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KbdllHookStruct
    { public uint VirtualKey, ScanCode, Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    { public IntPtr Hwnd; public uint Msg; public IntPtr WParam, LParam; public uint Time; public Point Point; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInputData
    { public int X, Y; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInputData
    { public ushort VirtualKey, Scan; public uint Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    { [FieldOffset(0)] public MouseInputData Mouse; [FieldOffset(0)] public KeyboardInputData Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct Input
    { public uint Type; public InputUnion Data; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetMessage(out Message message, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PeekMessage(out Message message, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out Point point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr rect, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
}
