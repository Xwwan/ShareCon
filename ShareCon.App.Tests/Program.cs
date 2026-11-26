using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ShareCon.App;
using ShareCon.Core;

static void Check(bool okay, string message)
{
    if (!okay) throw new Exception(message);
}

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static async Task Until(Func<bool> condition, string description)
{
    var until = DateTime.UtcNow.AddSeconds(5);
    while (!condition())
    {
        if (DateTime.UtcNow > until) throw new Exception("Timeout: " + description);
        await Task.Delay(20);
    }
}

string root = Path.Combine(Path.GetTempPath(), "sharecon-integration-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    int portA = FreePort(), portB = FreePort();
    while (portB == portA) portB = FreePort();
    var storeA = new SettingsStore(Path.Combine(root, "a"));
    var storeB = new SettingsStore(Path.Combine(root, "b"));
    var settingsA = new AppSettings { DeviceId = "00000000000000000000000000000001", Name = "A", ListenPort = portA };
    var settingsB = new AppSettings { DeviceId = "00000000000000000000000000000002", Name = "B", ListenPort = portB };
    storeA.Save(settingsA);
    storeB.Save(settingsB);
    var platformA = new FakePlatform("windows");
    var platformB = new FakePlatform("macos");
    await using var serviceA = new ShareConService(platformA, storeA, enableDiscovery: false);
    await using var serviceB = new ShareConService(platformB, storeB, enableDiscovery: false);
    serviceA.Start();
    serviceB.Start();
    string code = JsonSerializer.SerializeToElement(serviceB.GeneratePairCode()).GetProperty("code").GetString()!;
    await serviceA.PairAsync($"127.0.0.1:{portB}", code);
    await Until(() => platformA.RemoteActive == false && IsConnected(serviceA, settingsB.DeviceId) &&
        IsConnected(serviceB, settingsA.DeviceId), "paired sessions");
    Check(ReadPeerPort(serviceB, settingsA.DeviceId) == portA, "remote advertised port retained");

    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    platformA.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    platformA.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => platformA.RemoteActive && platformB.Received.Any(x => x.Kind == InputKind.Move), "edge switch");
    platformA.Emit(new(InputKind.ButtonDown, 1005, 400, 0, 0, 1, now));
    platformA.Emit(new(InputKind.Move, 1005, 400, 25, 10, 0, now));
    platformA.Emit(new(InputKind.Wheel, 1005, 400, 0, 1.5, 0, now));
    platformA.Emit(new(InputKind.KeyDown, 0, 0, 0, 0, 0xE0, now));
    platformA.Emit(new(InputKind.KeyDown, 0, 0, 0, 0, 0x06, now));
    await Until(() => platformB.Received.Any(x => x.Kind == InputKind.ButtonDown && x.Code == 1) &&
        platformB.Received.Any(x => x.Kind == InputKind.Move && x.X >= 25 && x.Y >= 400) &&
        platformB.Received.Any(x => x.Kind == InputKind.Wheel && x.DeltaY == 1.5) &&
        platformB.Received.Any(x => x.Kind == InputKind.KeyDown && x.Code == 0xE3) &&
        platformB.Received.Any(x => x.Kind == InputKind.KeyDown && x.Code == 0x06), "click and shortcut");
    platformA.Emit(new(InputKind.Move, 1005, 400, -60, 0, 0, now));
    await Until(() => !platformA.RemoteActive && platformB.Received.Any(x => x.Kind == InputKind.ButtonUp && x.Code == 1) &&
        platformB.Received.Any(x => x.Kind == InputKind.KeyUp && x.Code == 0xE3), "return across edge releases held inputs");

    platformA.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    platformA.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => platformA.RemoteActive, "second switch");
    serviceA.Disconnect(settingsB.DeviceId);
    await Until(() => !platformA.RemoteActive && platformB.ReleaseCount > 0, "disconnect returns and releases");
    await serviceA.ConnectAsync(settingsB.DeviceId);
    await Until(() => IsConnected(serviceA, settingsB.DeviceId) && IsConnected(serviceB, settingsA.DeviceId), "authenticated reconnect");
    platformA.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    platformA.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => platformA.RemoteActive, "third switch");
    platformA.TriggerEmergency();
    await Until(() => !platformA.RemoteActive && !IsConnected(serviceA, settingsB.DeviceId), "emergency return");
    Console.WriteLine("PASS: two-service pairing, advertised port, edge switch, click, drag, wheel, Ctrl-to-Command shortcut, held-input release, disconnect, reconnect, emergency return");
    await TestSixDevices(root);
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}

static bool IsConnected(ShareConService service, string id)
{
    var status = JsonSerializer.SerializeToElement(service.Status());
    foreach (var peer in status.GetProperty("peers").EnumerateArray())
        if (peer.GetProperty("deviceId").GetString() == id) return peer.GetProperty("connected").GetBoolean();
    return false;
}

static int ReadPeerPort(ShareConService service, string id)
{
    var status = JsonSerializer.SerializeToElement(service.Status());
    foreach (var peer in status.GetProperty("peers").EnumerateArray())
        if (peer.GetProperty("deviceId").GetString() == id) return peer.GetProperty("port").GetInt32();
    return -1;
}

static string ActiveId(ShareConService service) =>
    JsonSerializer.SerializeToElement(service.Status()).GetProperty("activeDeviceId").GetString()!;

static async Task TestSixDevices(string root)
{
    var services = new List<ShareConService>();
    var platforms = new List<FakePlatform>();
    var ids = Enumerable.Range(1, 6).Select(n => n.ToString("x32")).ToArray();
    var usedPorts = new HashSet<int>();
    var ports = new int[6];
    try
    {
        for (int i = 0; i < 6; i++)
        {
            int port;
            do port = FreePort(); while (!usedPorts.Add(port));
            ports[i] = port;
            var store = new SettingsStore(Path.Combine(root, "six-" + i));
            store.Save(new AppSettings { DeviceId = ids[i], Name = "six-" + i, ListenPort = port });
            var platform = new FakePlatform(i is 1 or 2 ? "macos" : "windows");
            var service = new ShareConService(platform, store, enableDiscovery: false);
            platforms.Add(platform);
            services.Add(service);
            service.Start();
        }

        for (int i = 1; i < 6; i++)
        {
            string code = JsonSerializer.SerializeToElement(services[i].GeneratePairCode())
                .GetProperty("code").GetString()!;
            await services[0].PairAsync($"127.0.0.1:{ports[i]}", code);
            int target = i;
            await Until(() => IsConnected(services[0], ids[target]) &&
                IsConnected(services[target], ids[0]), "six-device pairing " + i);
            services[0].UpdateLayout(ids[i], i * 1000, 0);
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        platforms[0].Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
        platforms[0].Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
        await Until(() => ActiveId(services[0]) == ids[1] &&
            platforms[1].Received.Any(x => x.Kind == InputKind.Move), "first of five peers");
        platforms[0].Emit(new(InputKind.Wheel, 0, 0, 0, 1, 0, now));
        await Until(() => platforms[1].Received.Any(x => x.Kind == InputKind.Wheel && x.DeltaY == 1),
            "wheel routed to first peer");
        for (int i = 2; i < 6; i++)
        {
            platforms[0].Emit(new(InputKind.Move, 0, 0, 1000, 0, 0, now));
            int target = i;
            await Until(() => ActiveId(services[0]) == ids[target] &&
                platforms[target].Received.Any(x => x.Kind == InputKind.Move), "cross to peer " + i);
            platforms[0].Emit(new(InputKind.Wheel, 0, 0, 0, i, 0, now));
            await Until(() => platforms[target].Received.Any(x => x.Kind == InputKind.Wheel && x.DeltaY == target),
                "wheel routed to peer " + i);
        }
        for (int i = 4; i >= 0; i--)
        {
            platforms[0].Emit(new(InputKind.Move, 0, 0, -1000, 0, 0, now));
            int target = i;
            await Until(() => ActiveId(services[0]) == ids[target], "return through peer " + i);
        }
        Check(!platforms[0].RemoteActive, "six-device return to local input");
        for (int i = 1; i < 6; i++)
        {
            for (int j = 1; j < 6; j++)
            {
                if (i == j) continue;
                Check(!platforms[j].Received.Any(x => x.Kind == InputKind.Wheel && x.DeltaY == i),
                    "wheel was delivered to a nonactive peer");
            }
        }
        Console.WriteLine("PASS: six services (two macOS, four Windows), five authenticated sessions and adjacent-device switching in both directions");
    }
    finally
    {
        foreach (var service in services) await service.DisposeAsync();
    }
}

sealed class FakePlatform(string id) : IInputPlatform
{
    private Action<InputEvent>? _onInput;
    private int _remote;
    private int _releases;
    public string PlatformId => id;
    public bool HasCapturePermission => true;
    public bool HasInjectPermission => true;
    public bool RemoteActive => Volatile.Read(ref _remote) != 0;
    public int ReleaseCount => Volatile.Read(ref _releases);
    public ConcurrentQueue<InputEvent> Received { get; } = new();
    public event Action? EmergencyRequested;
    public void TriggerEmergency() => EmergencyRequested?.Invoke();
    public IReadOnlyList<DisplayInfo> GetDisplays() => [new("fake", 0, 0, 1000, 800, 1, 1000, 800)];
    public void RequestPermissions() { }
    public void StartCapture(Action<InputEvent> onInput) => _onInput = onInput;
    public void StopCapture() => _onInput = null;
    public void Emit(InputEvent input) => _onInput?.Invoke(input);
    public void Inject(InputEvent input) => Received.Enqueue(input);
    public void ReleaseAll() => Interlocked.Increment(ref _releases);
    public void SetRemoteActive(bool active) => Volatile.Write(ref _remote, active ? 1 : 0);
}
