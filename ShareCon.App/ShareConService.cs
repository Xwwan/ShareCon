using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using ShareCon.Core;

namespace ShareCon.App;

public sealed class ShareConService : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SettingsStore _store;
    private readonly AppSettings _settings;
    private readonly IInputPlatform _platform;
    private readonly bool _enableDiscovery;
    private readonly Dictionary<string, PeerSession> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _connecting = new(StringComparer.Ordinal);
    private readonly HashSet<int> _heldKeys = [];
    private readonly HashSet<int> _heldButtons = [];
    private readonly HashSet<PeerSession> _waitingControllers = [];
    private readonly HashSet<string> _busyPeers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _handshakeSlots = new(8, 8);
    private TcpListener? _listener;
    private LanDiscovery? _discovery;
    private string? _discoveryError;
    private Task? _acceptTask, _maintenanceTask;
    private SwitchStateMachine _switch = null!;
    private double _localMinX, _localMinY;
    private int _localWidth, _localHeight;
    private double _localScale;
    private double _leftEdgeStep = 1, _rightEdgeStep = 1;
    private double _topEdgeStep = 1, _bottomEdgeStep = 1;
    private double? _lastLocalX, _lastLocalY;
    private string? _pairCode;
    private DateTimeOffset _pairCodeExpires;
    private long _pairCodeEpoch;
    private int _pairAttempts;
    private PeerSession? _inboundOwner;
    private bool _captureStarted;
    private string? _captureError;

    public ShareConService(IInputPlatform platform, SettingsStore store, bool enableDiscovery = true)
    {
        _platform = platform;
        _store = store;
        _enableDiscovery = enableDiscovery;
        _settings = store.Load();
        RefreshDisplaysLocked();
        _platform.EmergencyRequested += () => _ = Task.Run(EmergencyReturn);
    }

    public string DeviceId => _settings.DeviceId;
    public int ListenPort => _settings.ListenPort;

    public void Start()
    {
        TryStartCapture();
        _listener = new TcpListener(IPAddress.Any, ListenPort);
        _listener.Start();
        _acceptTask = Task.Run(AcceptLoopAsync);
        _maintenanceTask = Task.Run(MaintenanceLoopAsync);
        if (_enableDiscovery)
        {
            try
            {
                _discovery = new LanDiscovery(LocalHello());
                _discovery.Start();
            }
            catch (Exception ex) { _discoveryError = ex.Message; }
        }
    }

    private void TryStartCapture()
    {
        lock (_gate)
        {
            if (_captureStarted) return;
            try
            {
                if (!_platform.HasCapturePermission)
                    throw new InvalidOperationException("当前会话没有输入监听权限或交互桌面");
                _platform.StartCapture(HandlePhysicalInput);
                _captureStarted = true;
                _captureError = null;
            }
            catch (Exception ex) { _captureError = ex.Message; }
        }
    }

    public void RequestPermissions()
    {
        _platform.RequestPermissions();
        TryStartCapture();
        lock (_gate) RefreshNegotiatedSessionsLocked();
    }

    private void RefreshNegotiatedSessionsLocked()
    {
        var capabilities = LocalHello().Capabilities;
        foreach (var session in _sessions.Values.ToArray())
            if (session.LocalCapabilities != capabilities)
                session.Close(); // Reconnect performs a fresh capability handshake.
    }

    private void RefreshDisplaysLocked()
    {
        var displays = _platform.GetDisplays();
        if (displays.Count == 0)
        {
            _localMinX = _localMinY = 0;
            _localWidth = _localHeight = 1;
            _localScale = 1;
            _leftEdgeStep = _rightEdgeStep = _topEdgeStep = _bottomEdgeStep = 1;
        }
        else
        {
            _localMinX = displays.Min(d => d.X);
            _localMinY = displays.Min(d => d.Y);
            double right = displays.Max(d => d.X + d.Width);
            double bottom = displays.Max(d => d.Y + d.Height);
            _localWidth = Math.Max(1, (int)Math.Ceiling(right - _localMinX));
            _localHeight = Math.Max(1, (int)Math.Ceiling(bottom - _localMinY));
            _localScale = Math.Max(0.1, displays[0].Scale);
            _leftEdgeStep = Math.Max(1, displays.Where(d => d.X == _localMinX).Max(d => d.Scale));
            _rightEdgeStep = Math.Max(1, displays.Where(d => d.X + d.Width == right).Max(d => d.Scale));
            _topEdgeStep = Math.Max(1, displays.Where(d => d.Y == _localMinY).Max(d => d.Scale));
            _bottomEdgeStep = Math.Max(1, displays.Where(d => d.Y + d.Height == bottom).Max(d => d.Scale));
        }
        RebuildTopologyLocked();
    }

    private void RebuildTopologyLocked()
    {
        var nodes = new List<ScreenNode>
        {
            new(_settings.DeviceId, _settings.DeviceId, 0, 0,
                _localWidth / _localScale, _localHeight / _localScale,
                _localWidth, _localHeight)
        };
        foreach (var peer in _settings.Peers)
        {
            var scale = Math.Max(0.1, peer.Scale);
            nodes.Add(new ScreenNode(peer.DeviceId, peer.DeviceId, peer.X, peer.Y,
                peer.Width / scale, peer.Height / scale, peer.Width, peer.Height));
        }
        _switch = new SwitchStateMachine(new ScreenTopology(nodes), _settings.DeviceId,
            _localWidth / 2.0, _localHeight / 2.0);
        _lastLocalX = _lastLocalY = null;
        _platform.SetRemoteActive(false);
    }

    private DeviceHello LocalHello() => new(_settings.DeviceId, _settings.Name,
        _localWidth, _localHeight, _localScale,
        new DeviceCapabilities(_captureStarted && _platform.HasCapturePermission,
            _platform.HasInjectPermission,
            Pointer: true, Keyboard: true, Text: false, Touch: false),
        _platform.PlatformId, _settings.ListenPort);

    public object Status()
    {
        lock (_gate)
        {
            var active = _switch.ActiveDeviceId;
            bool pairWindowOpen = _pairCode is not null && _pairCodeExpires > DateTimeOffset.UtcNow &&
                _pairAttempts < 5;
            return new
            {
                deviceId = _settings.DeviceId,
                name = _settings.Name,
                platform = _platform.PlatformId,
                listenPort = _settings.ListenPort,
                discoveryError = _discoveryError,
                lanAddresses = LocalAddresses(),
                pairCode = pairWindowOpen ? _pairCode : null,
                pairCodeExpires = pairWindowOpen ? _pairCodeExpires : (DateTimeOffset?)null,
                permissions = new { capture = _platform.HasCapturePermission, inject = _platform.HasInjectPermission,
                    captureStarted = _captureStarted, error = _captureError ?? _platform.RuntimeError },
                activeDeviceId = active,
                incomingControllerDeviceId = _inboundOwner?.Remote.DeviceId,
                local = new { width = _localWidth, height = _localHeight, scale = _localScale,
                    layoutWidth = _localWidth / _localScale, layoutHeight = _localHeight / _localScale },
                peers = _settings.Peers.Select(p =>
                {
                    _sessions.TryGetValue(p.DeviceId, out var session);
                    bool connected = session is not null && !session.IsClosed;
                    return new
                    {
                        deviceId = p.DeviceId, name = p.Name, host = p.Host, port = p.Port,
                        platform = p.PlatformId, connected,
                        busy = _busyPeers.Contains(p.DeviceId),
                        canControlPointer = connected && session!.Capabilities.LocalToRemote.Pointer,
                        canControlKeyboard = connected && session!.Capabilities.LocalToRemote.Keyboard,
                        canReceivePointer = connected && session!.Capabilities.RemoteToLocal.Pointer,
                        canReceiveKeyboard = connected && session!.Capabilities.RemoteToLocal.Keyboard,
                        width = p.Width, height = p.Height, scale = p.Scale,
                        layoutWidth = p.Width / Math.Max(0.1, p.Scale),
                        layoutHeight = p.Height / Math.Max(0.1, p.Scale), x = p.X, y = p.Y
                    };
                }).ToArray()
            };
        }
    }

    public object DiscoveredDevices()
    {
        var found = _discovery?.Snapshot() ?? Array.Empty<DiscoveredDevice>();
        lock (_gate)
        {
            return found.Select(device =>
            {
                var peer = _settings.Peers.FirstOrDefault(p => p.DeviceId == device.DeviceId);
                return new
                {
                    id = device.DeviceId, name = device.Name, platform = device.PlatformId,
                    address = device.Address, port = device.Port,
                    lastSeenUtc = device.LastSeenUtc,
                    paired = peer is not null,
                    connected = _sessions.TryGetValue(device.DeviceId, out var session) && !session.IsClosed
                };
            }).ToArray();
        }
    }

    private static string[] LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    n.NetworkInterfaceType is not NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(a.Address))
        .Select(a => a.Address.ToString()).Distinct().ToArray();

    public object GeneratePairCode()
    {
        lock (_gate)
        {
            _pairCode = PairingCode.Generate();
            _pairCodeExpires = DateTimeOffset.UtcNow.AddMinutes(5);
            _pairCodeEpoch++;
            _pairAttempts = 0;
            return new { code = _pairCode, expires = _pairCodeExpires };
        }
    }

    public async Task PairAsync(string host, string code)
    {
        var (hostname, port) = ParseHost(host);
        var client = new TcpClient { NoDelay = true };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await client.ConnectAsync(hostname, port, timeout.Token);
            var stream = client.GetStream();
            await WritePreludeAsync(stream, 1, _settings.DeviceId, timeout.Token);
            var localHello = LocalHello();
            var handshake = await SecureChannel.PairAsClientAsync(stream, localHello, code, timeout.Token);
            // The PAKE proof authenticates the code, but the receiver must also
            // finish its one-use window check and persist the pair. Wait for its
            // encrypted acceptance before saving anything locally.
            var accepted = await handshake.Channel.ReceiveAsync(timeout.Token);
            if (accepted.Type != FrameType.Control)
                throw new AuthenticationException("配对确认无效");
            var confirmation = accepted.ReadControl<JsonElement>();
            if (confirmation.ValueKind != JsonValueKind.Object ||
                !confirmation.TryGetProperty("type", out var type) || type.GetString() != "pair-accepted" ||
                !confirmation.TryGetProperty("version", out var version) || version.GetInt32() != 1)
                throw new AuthenticationException("配对确认无效");
            if (handshake.Remote.DeviceId == _settings.DeviceId)
                throw new AuthenticationException("不能与本机配对");
            lock (_gate)
            {
                SavePeerLocked(handshake.Remote, hostname, handshake.Remote.ListenPort,
                    handshake.SharedSecret, pairInitiator: true);
                RegisterSessionLocked(client, handshake, localHello.Capabilities);
            }
        }
        catch { client.Dispose(); throw; }
    }

    public async Task ConnectAsync(string deviceId)
    {
        PeerConfig peer;
        lock (_gate)
        {
            peer = _settings.Peers.FirstOrDefault(p => p.DeviceId == deviceId)
                ?? throw new ArgumentException("未知设备");
            if (_sessions.TryGetValue(deviceId, out var existing) && !existing.IsClosed) return;
            if (!_connecting.Add(deviceId)) return;
        }
        try
        {
            // Discovery is an unauthenticated address hint. Only save a new address
            // after the normal authenticated handshake proves the peer identity.
            var targets = new List<(string Host, int Port)> { (peer.Host, peer.Port) };
            var seen = _discovery?.Snapshot().FirstOrDefault(d => d.DeviceId == deviceId);
            if (seen is not null && !targets.Contains((seen.Address, seen.Port)))
                targets.Add((seen.Address, seen.Port));
            Exception? lastError = null;
            foreach (var target in targets)
            {
                var client = new TcpClient { NoDelay = true };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(targets.Count == 1 ? 10 : 5));
                try
                {
                    await client.ConnectAsync(target.Host, target.Port, timeout.Token);
                    var stream = client.GetStream();
                    await WritePreludeAsync(stream, 2, _settings.DeviceId, timeout.Token);
                    var localHello = LocalHello();
                    var handshake = await SecureChannel.ConnectAsClientAsync(stream, localHello,
                        Convert.FromBase64String(peer.Secret), peer.DeviceId, timeout.Token);
                    lock (_gate)
                    {
                        peer.Host = target.Host;
                        UpdatePeerLocked(peer, handshake.Remote);
                        RegisterSessionLocked(client, handshake, localHello.Capabilities);
                    }
                    return;
                }
                catch (Exception ex) { client.Dispose(); lastError = ex; }
            }
            throw lastError ?? new IOException("没有可用的设备地址");
        }
        finally { lock (_gate) _connecting.Remove(deviceId); }
    }

    private static (string Host, int Port) ParseHost(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 255 ||
            !Uri.TryCreate("tcp://" + raw.Trim(), UriKind.Absolute, out var uri) ||
            uri.Host.Length == 0 || uri.AbsolutePath != "/")
            throw new ArgumentException("请输入设备的 IP 地址或主机名，可附加 :端口");
        int port = uri.IsDefaultPort ? 43822 : uri.Port;
        if (port is < 1 or > 65535) throw new ArgumentException("端口无效");
        return (uri.Host, port);
    }

    private static async Task WritePreludeAsync(Stream stream, byte mode, string deviceId, CancellationToken ct)
    {
        byte[] id = Encoding.UTF8.GetBytes(deviceId);
        if (id.Length is < 1 or > 128) throw new InvalidDataException("设备 ID 无效");
        await stream.WriteAsync(new byte[] { mode, (byte)id.Length }, ct);
        await stream.WriteAsync(id, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<(byte Mode, string DeviceId)> ReadPreludeAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[2];
        await stream.ReadExactlyAsync(header, ct);
        if (header[0] is not (1 or 2) || header[1] is < 1 or > 128)
            throw new InvalidDataException("连接前导无效");
        byte[] id = new byte[header[1]];
        await stream.ReadExactlyAsync(id, ct);
        return (header[0], new UTF8Encoding(false, true).GetString(id));
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(_stop.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (_stop.IsCancellationRequested) { break; }
            if (!_handshakeSlots.Wait(0)) { client.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { await HandleIncomingAsync(client); }
                finally { _handshakeSlots.Release(); }
            });
        }
    }

    private async Task HandleIncomingAsync(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stream = client.GetStream();
            var (mode, preludeId) = await ReadPreludeAsync(stream, timeout.Token);
            ChannelHandshake handshake;
            DeviceHello localHello = LocalHello();
            long pairingEpoch = 0;
            if (mode == 1)
            {
                string code;
                lock (_gate)
                {
                    code = _pairCodeExpires > DateTimeOffset.UtcNow ? _pairCode ?? "" : "";
                    if (code.Length == 0) throw new AuthenticationException("配对窗口未开启");
                    // Five decimal digits cannot safely support unlimited online guesses.
                    // Count every handshake start, including stalled or failed proofs.
                    if (_pairAttempts >= 5) throw new AuthenticationException("配对尝试次数已用尽，请生成新配对码");
                    _pairAttempts++;
                    pairingEpoch = _pairCodeEpoch;
                }
                handshake = await SecureChannel.PairAsServerAsync(stream, localHello, code, timeout.Token);
                lock (_gate)
                    if (_pairCodeEpoch != pairingEpoch || _pairCode != code || _pairCodeExpires <= DateTimeOffset.UtcNow)
                        throw new AuthenticationException("配对码已更新或过期");
            }
            else
            {
                byte[] secret;
                lock (_gate)
                {
                    var peer = _settings.Peers.FirstOrDefault(p => p.DeviceId == preludeId)
                        ?? throw new AuthenticationException("未配对设备");
                    secret = Convert.FromBase64String(peer.Secret);
                }
                handshake = await SecureChannel.ConnectAsServerAsync(stream, localHello, secret, timeout.Token);
            }
            if (handshake.Remote.DeviceId != preludeId || preludeId == _settings.DeviceId)
                throw new AuthenticationException("握手设备 ID 不匹配");
            bool pairedNow = mode == 1;
            lock (_gate)
            {
                if (mode == 1)
                {
                    if (_pairCodeEpoch != pairingEpoch || _pairCode is null ||
                        _pairCodeExpires <= DateTimeOffset.UtcNow)
                        throw new AuthenticationException("配对窗口已关闭");
                    _pairCode = null;
                    _pairCodeExpires = DateTimeOffset.MinValue;
                    _pairCodeEpoch++;
                    var host = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
                    SavePeerLocked(handshake.Remote, host, handshake.Remote.ListenPort,
                        handshake.SharedSecret, pairInitiator: false);
                }
                else
                {
                    var peer = _settings.Peers.First(p => p.DeviceId == preludeId);
                    peer.Host = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
                    UpdatePeerLocked(peer, handshake.Remote);
                }
                if (!pairedNow)
                    RegisterSessionLocked(client, handshake, localHello.Capabilities,
                        bootstrapLegacy: true);
            }
            if (pairedNow)
            {
                await handshake.Channel.SendControlAsync(new { type = "pair-accepted", version = 1 }, timeout.Token);
                lock (_gate)
                    RegisterSessionLocked(client, handshake, localHello.Capabilities,
                        bootstrapLegacy: false);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"连接被拒绝：{ex.GetType().Name}: {ex.Message}");
            client.Dispose();
        }
    }

    private void SavePeerLocked(DeviceHello hello, string host, int port, byte[] secret,
        bool pairInitiator)
    {
        var peer = _settings.Peers.FirstOrDefault(p => p.DeviceId == hello.DeviceId);
        if (peer is null)
        {
            peer = new PeerConfig { DeviceId = hello.DeviceId };
            var right = Math.Max(_localWidth / _localScale,
                _settings.Peers.Select(p => p.X + p.Width / Math.Max(0.1, p.Scale)).DefaultIfEmpty(0).Max());
            peer.X = right;
            peer.Y = 0;
            _settings.Peers.Add(peer);
        }
        peer.Host = host;
        peer.Port = port;
        peer.Secret = Convert.ToBase64String(secret);
        // A new pair starts with the initiator's placement. The receiver will
        // mirror it as soon as the authenticated session carries the snapshot.
        peer.LayoutRevision = pairInitiator ? 1 : 0;
        peer.LayoutWriterId = pairInitiator ? _settings.DeviceId : "";
        UpdatePeerLocked(peer, hello);
    }

    private void UpdatePeerLocked(PeerConfig peer, DeviceHello hello)
    {
        peer.Name = hello.Name;
        peer.PlatformId = hello.PlatformId;
        peer.Port = hello.ListenPort;
        peer.Width = hello.Width;
        peer.Height = hello.Height;
        peer.Scale = hello.Scale;
        _store.Save(_settings);
        if (!_switch.IsRemote) RebuildTopologyLocked();
    }

    private void RegisterSessionLocked(TcpClient client, ChannelHandshake handshake,
        DeviceCapabilities localCapabilities,
        bool bootstrapLegacy = true)
    {
        if (_sessions.TryGetValue(handshake.Remote.DeviceId, out var prior)) prior.Close();
        var peer = _settings.Peers.First(p => p.DeviceId == handshake.Remote.DeviceId);
        // Existing settings did not have a revision. Pick one deterministic
        // side so the first reconnect converges without two rev-1 snapshots.
        if (bootstrapLegacy && peer.LayoutRevision == 0 &&
            string.CompareOrdinal(_settings.DeviceId, peer.DeviceId) < 0)
        {
            peer.LayoutRevision = 1;
            peer.LayoutWriterId = _settings.DeviceId;
            _store.Save(_settings);
        }
        var session = new PeerSession(client, handshake, localCapabilities,
            OnRemoteInput, OnRemoteLayout, OnOwnershipUpdate, OnSessionClosed);
        _sessions[handshake.Remote.DeviceId] = session;
        session.Start();
        if (peer.LayoutRevision > 0)
            session.QueueLayout(new LayoutUpdate(LayoutUpdate.CurrentVersion,
                peer.X, peer.Y, peer.LayoutRevision, peer.LayoutWriterId));
        RefreshNegotiatedSessionsLocked();
    }

    private void HandlePhysicalInput(InputEvent input)
    {
        lock (_gate)
        {
            if (input.Kind == InputKind.KeyDown) _heldKeys.Add(input.Code);
            if (input.Kind == InputKind.KeyUp) _heldKeys.Remove(input.Code);
            if (input.Kind == InputKind.ButtonDown) _heldButtons.Add(input.Code);
            if (input.Kind == InputKind.ButtonUp) _heldButtons.Remove(input.Code);
            // The low-level hook still reports physical presses while swallowing
            // them. Keep the held snapshot current without moving the local cursor.
            if (_inboundOwner is not null) return;
            if (input.Kind == InputKind.Move) HandleMoveLocked(input);
            else if (_switch.IsRemote)
            {
                var step = _switch.Move(0, 0);
                SendToActiveLocked(input with { X = step.PixelX, Y = step.PixelY });
            }
        }
    }

    private void HandleMoveLocked(InputEvent input)
    {
        double dx, dy;
        if (_switch.IsRemote) { dx = input.DeltaX; dy = input.DeltaY; }
        else
        {
            if (_lastLocalX is null || _lastLocalY is null)
            {
                _lastLocalX = input.X;
                _lastLocalY = input.Y;
                _switch.SetLocalPosition(input.X - _localMinX, input.Y - _localMinY);
                return;
            }
            double oldX = _lastLocalX.Value, oldY = _lastLocalY.Value;
            _switch.SetLocalPosition(oldX - _localMinX, oldY - _localMinY);
            dx = PreserveClippedEdgeMotion(input.X - oldX, input.DeltaX,
                input.X, oldX, _localMinX, _localMinX + _localWidth,
                _leftEdgeStep, _rightEdgeStep);
            dy = PreserveClippedEdgeMotion(input.Y - oldY, input.DeltaY,
                input.Y, oldY, _localMinY, _localMinY + _localHeight,
                _topEdgeStep, _bottomEdgeStep);
            _lastLocalX = input.X;
            _lastLocalY = input.Y;
        }
        var before = _switch.ActiveDeviceId;
        var step = _switch.Move(dx, dy);
        if (step.Switched)
        {
            if (before != _settings.DeviceId)
            {
                ReleaseHeldOnPeerLocked(before, input.Timestamp);
                QueueOwnershipReleaseLocked(before);
            }
            if (step.IsRemote && _busyPeers.Contains(step.DeviceId))
            {
                // A busy receiver has already declined control. Keep local input
                // responsive until it announces that its current owner left.
                var home = _switch.ReturnHome();
                _platform.SetRemoteActive(false);
                if (before != _settings.DeviceId)
                {
                    double x = _localMinX + home.PixelX, y = _localMinY + home.PixelY;
                    _platform.Inject(input with { X = x, Y = y, DeltaX = 0, DeltaY = 0 });
                    _lastLocalX = x;
                    _lastLocalY = y;
                }
                NotifyWaitingAvailableLocked();
                return;
            }
            _platform.SetRemoteActive(step.IsRemote);
            if (step.IsRemote) ReplayHeldOnPeerLocked(step.DeviceId, step, input.Timestamp);
            else
            {
                _platform.Inject(input with { X = _localMinX + step.PixelX,
                    Y = _localMinY + step.PixelY, DeltaX = 0, DeltaY = 0 });
                _lastLocalX = _localMinX + step.PixelX;
                _lastLocalY = _localMinY + step.PixelY;
                NotifyWaitingAvailableLocked();
            }
        }
        if (step.IsRemote)
            SendToActiveLocked(input with { X = step.PixelX, Y = step.PixelY });
    }

    private static double PreserveClippedEdgeMotion(double observed, double reported,
        double position, double previous, double min, double max,
        double lowStep, double highStep)
    {
        // Quartz can keep the cursor location pinned at the outermost display
        // pixel while still reporting outward mouse movement. A display's last
        // reachable location may be one scaled point before its physical end.
        if (position <= min + lowStep - 1 && (observed < 0 || reported < 0))
            return Math.Min(Math.Min(observed, reported), min - previous);
        if (position >= max - highStep && (observed > 0 || reported > 0))
            return Math.Max(Math.Max(observed, reported), max - previous);
        return observed;
    }

    private void SendToActiveLocked(InputEvent input)
    {
        var target = _switch.ActiveDeviceId;
        if (!_sessions.TryGetValue(target, out var session) || session.IsClosed)
        {
            ReturnHomeLocked();
            return;
        }
        if (input.Kind is InputKind.KeyDown or InputKind.KeyUp)
            input = input with { Code = MapShortcutModifier(input.Code, session.Remote.PlatformId) };
        if (!session.QueueInput(input)) ReturnHomeLocked();
    }

    private int MapShortcutModifier(int code, string targetPlatform)
    {
        if (_platform.PlatformId == targetPlatform) return code;
        if (_platform.PlatformId is not ("windows" or "macos") || targetPlatform is not ("windows" or "macos")) return code;
        return code switch { 0xE0 => 0xE3, 0xE4 => 0xE7, 0xE3 => 0xE0, 0xE7 => 0xE4, _ => code };
    }

    private void ReplayHeldOnPeerLocked(string deviceId, SwitchStep step, long timestamp)
    {
        if (!_sessions.TryGetValue(deviceId, out var session)) return;
        session.QueueInput(new InputEvent(InputKind.Move, step.PixelX, step.PixelY, 0, 0, 0, timestamp));
        foreach (var button in _heldButtons)
            session.QueueInput(new InputEvent(InputKind.ButtonDown, step.PixelX, step.PixelY, 0, 0, button, timestamp));
        foreach (var key in _heldKeys)
            session.QueueInput(new InputEvent(InputKind.KeyDown, step.PixelX, step.PixelY, 0, 0,
                MapShortcutModifier(key, session.Remote.PlatformId), timestamp));
    }

    private void ReleaseHeldOnPeerLocked(string deviceId, long timestamp)
    {
        if (!_sessions.TryGetValue(deviceId, out var session)) return;
        foreach (var key in _heldKeys)
            session.QueueInput(new InputEvent(InputKind.KeyUp, 0, 0, 0, 0,
                MapShortcutModifier(key, session.Remote.PlatformId), timestamp));
        foreach (var button in _heldButtons)
            session.QueueInput(new InputEvent(InputKind.ButtonUp, 0, 0, 0, 0, button, timestamp));
    }

    private void QueueOwnershipReleaseLocked(string deviceId)
    {
        if (_sessions.TryGetValue(deviceId, out var session))
            session.QueueOwnership(OwnershipUpdate.Release);
    }

    private void OnRemoteInput(PeerSession session, InputEvent input)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.Remote.DeviceId, out var current) || current != session)
                return;
            if (_inboundOwner != session)
            {
                bool localOutboundWins = _switch.IsRemote &&
                    string.CompareOrdinal(_settings.DeviceId, session.Remote.DeviceId) < 0;
                if (_inboundOwner is not null || localOutboundWins)
                {
                    if (_waitingControllers.Add(session))
                        session.QueueOwnership(OwnershipUpdate.Busy);
                    return;
                }
                // Keep the OS hook suppressing physical input throughout an
                // outbound-to-inbound handoff. Releasing outbound first would
                // briefly let a physical move or held key reach the local OS.
                try
                {
                    _platform.SetInboundControlActive(true);
                    if (_switch.IsRemote)
                        ReturnHomeLocked(notifyWaiters: false);
                }
                catch
                {
                    try { _platform.SetInboundControlActive(false); }
                    catch { /* The session will close; the platform clears its flag first. */ }
                    throw;
                }
                _waitingControllers.Remove(session);
                _inboundOwner = session;
                _lastLocalX = _lastLocalY = null;
            }
            // Receiving a remote move uses our own virtual desktop origin.
            if (input.Kind is InputKind.Move or InputKind.ButtonDown or InputKind.ButtonUp)
                input = input with { X = _localMinX + input.X, Y = _localMinY + input.Y };
            _platform.Inject(input);
        }
    }

    private void OnOwnershipUpdate(PeerSession session, OwnershipUpdate update)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.Remote.DeviceId, out var current) || current != session)
                return;
            switch (update.Action)
            {
                case OwnershipUpdate.Release:
                    if (_inboundOwner == session) ReleaseInboundOwnerLocked();
                    break;
                case OwnershipUpdate.Busy:
                    _busyPeers.Add(session.Remote.DeviceId);
                    if (_switch.ActiveDeviceId == session.Remote.DeviceId) ReturnHomeLocked();
                    break;
                case OwnershipUpdate.Available:
                    _busyPeers.Remove(session.Remote.DeviceId);
                    break;
            }
        }
    }

    private void ReleaseInboundOwnerLocked()
    {
        if (_inboundOwner is null) return;
        _inboundOwner = null;
        // Exactly one source can have injected state. Release it before the
        // physical input stream becomes visible on this desktop again.
        try { _platform.ReleaseAll(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"远端按键释放失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // Even if injection is blocked by a privileged window, never leave
            // the user's physical mouse and keyboard swallowed by the hook.
            try { _platform.SetInboundControlActive(false); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"本机输入恢复失败：{ex.GetType().Name}: {ex.Message}");
            }
            _lastLocalX = _lastLocalY = null;
            NotifyWaitingAvailableLocked();
        }
    }

    private void NotifyWaitingAvailableLocked()
    {
        if (_inboundOwner is not null || _switch.IsRemote) return;
        foreach (var waiting in _waitingControllers)
            waiting.QueueOwnership(OwnershipUpdate.Available);
        _waitingControllers.Clear();
    }

    private void OnRemoteLayout(PeerSession session, LayoutUpdate update)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.Remote.DeviceId, out var current) || current != session)
                return;
            if (update.WriterId != _settings.DeviceId && update.WriterId != session.Remote.DeviceId)
                throw new InvalidDataException("Layout writer does not belong to the paired devices");
            var peer = _settings.Peers.First(p => p.DeviceId == session.Remote.DeviceId);
            int order = update.Revision.CompareTo(peer.LayoutRevision);
            if (order == 0)
                order = string.CompareOrdinal(update.WriterId, peer.LayoutWriterId);
            if (order <= 0) return;
            double x = -update.X, y = -update.Y;
            bool moved = peer.X != x || peer.Y != y;
            if (moved) ReturnHomeLocked();
            peer.X = x;
            peer.Y = y;
            peer.LayoutRevision = update.Revision;
            peer.LayoutWriterId = update.WriterId;
            _store.Save(_settings);
            if (moved) RebuildTopologyLocked();
        }
    }

    private void OnSessionClosed(PeerSession session)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.Remote.DeviceId, out var current) || current != session) return;
            _sessions.Remove(session.Remote.DeviceId);
            _waitingControllers.Remove(session);
            _busyPeers.Remove(session.Remote.DeviceId);
            try
            {
                if (_switch.ActiveDeviceId == session.Remote.DeviceId) ReturnHomeLocked();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"断线切回失败：{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (_inboundOwner == session) ReleaseInboundOwnerLocked();
            }
        }
    }

    private void ReturnHomeLocked(bool notifyWaiters = true)
    {
        bool wasRemote = _switch.IsRemote;
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (wasRemote)
        {
            ReleaseHeldOnPeerLocked(_switch.ActiveDeviceId, timestamp);
            QueueOwnershipReleaseLocked(_switch.ActiveDeviceId);
        }
        var home = _switch.ReturnHome();
        _platform.SetRemoteActive(false);
        if (wasRemote)
        {
            double x = _localMinX + home.PixelX;
            double y = _localMinY + home.PixelY;
            try
            {
                _platform.Inject(new InputEvent(InputKind.Move, x, y, 0, 0, 0, timestamp));
                _lastLocalX = x;
                _lastLocalY = y;
            }
            catch (Exception ex)
            {
                _lastLocalX = _lastLocalY = null;
                Console.Error.WriteLine($"本机指针恢复失败：{ex.GetType().Name}: {ex.Message}");
            }
        }
        else _lastLocalX = _lastLocalY = null;
        if (notifyWaiters) NotifyWaitingAvailableLocked();
    }

    public void EmergencyReturn()
    {
        PeerSession[] sessions;
        lock (_gate)
        {
            try { ReturnHomeLocked(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"紧急切回失败：{ex.GetType().Name}: {ex.Message}");
            }
            sessions = [.. _sessions.Values];
        }
        foreach (var session in sessions)
        {
            try { session.Close(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"紧急断开失败：{ex.GetType().Name}: {ex.Message}");
            }
        }
        try { _platform.ReleaseAll(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"紧急按键释放失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { _platform.SetRemoteActive(false); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"紧急恢复出站输入失败：{ex.GetType().Name}: {ex.Message}");
            }
            try { _platform.SetInboundControlActive(false); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"紧急恢复本机输入失败：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public void Disconnect(string deviceId)
    {
        PeerSession? session;
        lock (_gate) _sessions.TryGetValue(deviceId, out session);
        session?.Close();
    }

    public void UpdateLayout(string deviceId, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > 100000 || Math.Abs(y) > 100000)
            throw new ArgumentException("布局坐标无效");
        lock (_gate)
        {
            var peer = _settings.Peers.FirstOrDefault(p => p.DeviceId == deviceId)
                ?? throw new ArgumentException("未知设备");
            if (peer.LayoutRevision >= long.MaxValue - 1)
                throw new InvalidOperationException("布局版本计数已用尽");
            ReturnHomeLocked();
            peer.X = x;
            peer.Y = y;
            peer.LayoutRevision = Math.Max(1, peer.LayoutRevision + 1);
            peer.LayoutWriterId = _settings.DeviceId;
            _store.Save(_settings);
            RebuildTopologyLocked();
            if (_sessions.TryGetValue(deviceId, out var session) && !session.IsClosed)
                session.QueueLayout(new LayoutUpdate(LayoutUpdate.CurrentVersion,
                    x, y, peer.LayoutRevision, peer.LayoutWriterId));
        }
    }

    private async Task MaintenanceLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _stop.Token);
                lock (_gate)
                {
                    var oldWidth = _localWidth;
                    var oldHeight = _localHeight;
                    var oldScale = _localScale;
                    var displays = _platform.GetDisplays();
                    var width = displays.Count == 0 ? 1 : (int)Math.Ceiling(displays.Max(d => d.X + d.Width) - displays.Min(d => d.X));
                    var height = displays.Count == 0 ? 1 : (int)Math.Ceiling(displays.Max(d => d.Y + d.Height) - displays.Min(d => d.Y));
                    var scale = displays.Count == 0 ? 1 : displays[0].Scale;
                    if (width != oldWidth || height != oldHeight || scale != oldScale)
                    {
                        ReturnHomeLocked();
                        foreach (var session in _sessions.Values.ToArray()) session.Close();
                        RefreshDisplaysLocked();
                    }
                }
                TryStartCapture();
                PeerConfig[] reconnect;
                lock (_gate)
                {
                    RefreshNegotiatedSessionsLocked();
                    reconnect = _settings.Peers.Where(p => string.CompareOrdinal(_settings.DeviceId, p.DeviceId) < 0 &&
                        !_sessions.ContainsKey(p.DeviceId) && !_connecting.Contains(p.DeviceId)).ToArray();
                }
                await Task.WhenAll(reconnect.Select(async peer =>
                {
                    try { await ConnectAsync(peer.DeviceId); }
                    catch { /* Retry at the next interval; never log input content. */ }
                }));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.Error.WriteLine($"维护循环：{ex.GetType().Name}: {ex.Message}"); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener?.Stop();
        EmergencyReturn();
        if (_discovery is not null) await _discovery.DisposeAsync();
        if (_acceptTask is not null) await _acceptTask;
        if (_maintenanceTask is not null) await _maintenanceTask;
        if (_captureStarted) _platform.StopCapture();
        _platform.ReleaseAll();
        if (_platform is IDisposable disposable) disposable.Dispose();
        _stop.Dispose();
    }
}
