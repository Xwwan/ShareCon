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
    await Until(() => ReadPeerLayout(serviceB, settingsA.DeviceId) == (-1000, 0),
        "new pair mirrors initiator layout");

    // Either physical keyboard and mouse can control the other device when its
    // mirrored screen is adjacent. This is independent of pairing direction.
    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    platformB.Emit(new(InputKind.Move, 5, 400, 0, 0, 0, now));
    platformB.Emit(new(InputKind.Move, -5, 400, -10, 0, 0, now));
    await Until(() => platformB.RemoteActive && platformA.Received.Any(x =>
        x.Kind == InputKind.Move && x.X >= 990 && x.Y == 400), "reverse physical controller");
    platformB.Emit(new(InputKind.Move, -5, 400, 20, 0, 0, now));
    await Until(() => !platformB.RemoteActive, "reverse controller returns home");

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
    var returnedMove = platformA.Received.Last(x => x.Kind == InputKind.Move);
    Check(returnedMove.X >= 900 && returnedMove.X < 1000 && returnedMove.Y == 410,
        $"normal edge return restores the crossing position, not screen center: ({returnedMove.X}, {returnedMove.Y})");

    platformA.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    platformA.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => platformA.RemoteActive, "second switch");
    serviceA.Disconnect(settingsB.DeviceId);
    await Until(() => !platformA.RemoteActive && platformB.ReleaseCount > 0, "disconnect returns and releases");
    returnedMove = platformA.Received.Last(x => x.Kind == InputKind.Move);
    Check(returnedMove.X >= 990 && returnedMove.X < 1000 && returnedMove.Y == 400,
        "disconnect restores last local edge");
    await serviceA.ConnectAsync(settingsB.DeviceId);
    await Until(() => IsConnected(serviceA, settingsB.DeviceId) && IsConnected(serviceB, settingsA.DeviceId), "authenticated reconnect");
    platformA.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    platformA.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => platformA.RemoteActive, "third switch");
    platformA.TriggerEmergency();
    await Until(() => !platformA.RemoteActive && !IsConnected(serviceA, settingsB.DeviceId), "emergency return");
    returnedMove = platformA.Received.Last(x => x.Kind == InputKind.Move);
    Check(returnedMove.X >= 990 && returnedMove.X < 1000 && returnedMove.Y == 400,
        "emergency return restores last local edge");

    await serviceA.ConnectAsync(settingsB.DeviceId);
    await Until(() => IsConnected(serviceA, settingsB.DeviceId) && IsConnected(serviceB, settingsA.DeviceId),
        "reconnect for layout sync");
    serviceA.UpdateLayout(settingsB.DeviceId, 1000, 120);
    await Until(() => ReadPeerLayout(serviceB, settingsA.DeviceId) == (-1000, -120),
        "A layout edit mirrors to B");
    serviceB.UpdateLayout(settingsA.DeviceId, -1100, -50);
    await Until(() => ReadPeerLayout(serviceA, settingsB.DeviceId) == (1100, 50),
        "B layout edit mirrors to A");

    serviceA.Disconnect(settingsB.DeviceId);
    await Until(() => !IsConnected(serviceA, settingsB.DeviceId) &&
        !IsConnected(serviceB, settingsA.DeviceId), "layout test disconnect");
    serviceB.UpdateLayout(settingsA.DeviceId, -1200, -75);
    await serviceA.ConnectAsync(settingsB.DeviceId);
    await Until(() => ReadPeerLayout(serviceA, settingsB.DeviceId) == (1200, 75),
        "offline layout edit syncs after reconnect");

    await Task.WhenAll(Task.Run(() => serviceA.UpdateLayout(settingsB.DeviceId, 1300, 150)),
        Task.Run(() => serviceB.UpdateLayout(settingsA.DeviceId, -1400, -160)));
    await Until(() =>
    {
        var a = ReadPeerLayout(serviceA, settingsB.DeviceId);
        var b = ReadPeerLayout(serviceB, settingsA.DeviceId);
        return a.X == -b.X && a.Y == -b.Y;
    }, "concurrent layout edits converge");
    var persistedA = storeA.Load().Peers.Single(p => p.DeviceId == settingsB.DeviceId);
    var persistedB = storeB.Load().Peers.Single(p => p.DeviceId == settingsA.DeviceId);
    Check(persistedA.X == -persistedB.X && persistedA.Y == -persistedB.Y &&
        persistedA.LayoutRevision == persistedB.LayoutRevision &&
        persistedA.LayoutWriterId == persistedB.LayoutWriterId,
        "converged layout and conflict marker persisted on both sides");
    Console.WriteLine("PASS: two-way control, edge return, pairing, click, drag, wheel, shortcut, release, reconnect, emergency return, two-way/offline/concurrent layout sync");
    await TestSixDevices(root);
    await TestLegacyLayoutMigration(root);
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

static (double X, double Y) ReadPeerLayout(ShareConService service, string id)
{
    var status = JsonSerializer.SerializeToElement(service.Status());
    foreach (var peer in status.GetProperty("peers").EnumerateArray())
        if (peer.GetProperty("deviceId").GetString() == id)
            return (peer.GetProperty("x").GetDouble(), peer.GetProperty("y").GetDouble());
    throw new Exception("Missing peer layout: " + id);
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
            await Until(() => ReadPeerLayout(services[target], ids[0]) == (-i * 1000, 0),
                "six-device pair layout sync " + i);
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

static async Task TestLegacyLayoutMigration(string root)
{
    var lowId = "00000000000000000000000000000011";
    var highId = "00000000000000000000000000000012";
    int lowPort = FreePort(), highPort;
    do highPort = FreePort(); while (highPort == lowPort);
    var lowStore = new SettingsStore(Path.Combine(root, "legacy-low"));
    var highStore = new SettingsStore(Path.Combine(root, "legacy-high"));
    lowStore.Save(new AppSettings { DeviceId = lowId, ListenPort = lowPort });
    highStore.Save(new AppSettings { DeviceId = highId, ListenPort = highPort });
    await using (var low = new ShareConService(new FakePlatform("windows"), lowStore, false))
    await using (var high = new ShareConService(new FakePlatform("macos"), highStore, false))
    {
        low.Start(); high.Start();
        string code = JsonSerializer.SerializeToElement(low.GeneratePairCode()).GetProperty("code").GetString()!;
        await high.PairAsync($"127.0.0.1:{lowPort}", code);
        await Until(() => ReadPeerLayout(low, highId) == (-1000, 0),
            "higher-ID pairing initiator sets first layout");
    }

    var lowSettings = lowStore.Load();
    var highSettings = highStore.Load();
    var lowPeer = lowSettings.Peers.Single(p => p.DeviceId == highId);
    var highPeer = highSettings.Peers.Single(p => p.DeviceId == lowId);
    lowPeer.X = 1000;
    highPeer.X = 1000;
    lowPeer.LayoutRevision = highPeer.LayoutRevision = 0;
    lowPeer.LayoutWriterId = highPeer.LayoutWriterId = "";
    lowStore.Save(lowSettings);
    highStore.Save(highSettings);

    await using (var low = new ShareConService(new FakePlatform("windows"), lowStore, false))
    await using (var high = new ShareConService(new FakePlatform("macos"), highStore, false))
    {
        low.Start(); high.Start();
        await low.ConnectAsync(highId);
        await Until(() => ReadPeerLayout(high, lowId) == (-1000, 0),
            "legacy layout deterministically mirrors lower-ID side");
        Check(lowStore.Load().Peers.Single().LayoutRevision == 1 &&
            highStore.Load().Peers.Single().LayoutWriterId == lowId,
            "legacy migration marker persisted");
    }
    Console.WriteLine("PASS: higher-ID pairing initiator and legacy layout migration");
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
