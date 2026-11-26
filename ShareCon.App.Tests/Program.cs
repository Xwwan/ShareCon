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

static async Task Until(Func<bool> condition, string description, int timeoutSeconds = 5)
{
    var until = DateTime.UtcNow.AddSeconds(timeoutSeconds);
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
    platformB.Emit(new(InputKind.Move, 0, 400, 0, 0, 0, now));
    platformB.Emit(new(InputKind.Move, 0, 400, -10, 0, 0, now));
    await Until(() => platformB.RemoteActive && platformA.Received.Any(x =>
        x.Kind == InputKind.Move && x.X >= 990 && x.Y == 400), "reverse physical controller");
    platformB.Emit(new(InputKind.Move, 0, 400, 20, 0, 0, now));
    await Until(() => !platformB.RemoteActive && !platformA.InboundActive,
        "reverse controller returns home and releases the receiver");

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
    await TestMacClippedEdges(root);
    await TestCapabilityRenegotiation(root);
    await TestOwnershipContention(root);
    await TestPairAttemptLimit(root);
    await TestConcurrentPairCommit(root);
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

static bool CanControlPointer(ShareConService service, string id)
{
    var status = JsonSerializer.SerializeToElement(service.Status());
    foreach (var peer in status.GetProperty("peers").EnumerateArray())
        if (peer.GetProperty("deviceId").GetString() == id)
            return peer.GetProperty("connected").GetBoolean() &&
                peer.GetProperty("canControlPointer").GetBoolean();
    return false;
}

static string ActiveId(ShareConService service) =>
    JsonSerializer.SerializeToElement(service.Status()).GetProperty("activeDeviceId").GetString()!;

static string? IncomingControllerId(ShareConService service) =>
    JsonSerializer.SerializeToElement(service.Status()).GetProperty("incomingControllerDeviceId").GetString();

static bool PeerBusy(ShareConService service, string id)
{
    var status = JsonSerializer.SerializeToElement(service.Status());
    foreach (var peer in status.GetProperty("peers").EnumerateArray())
        if (peer.GetProperty("deviceId").GetString() == id) return peer.GetProperty("busy").GetBoolean();
    return false;
}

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

static async Task TestMacClippedEdges(string root)
{
    const string macId = "00000000000000000000000000000021";
    const string winId = "00000000000000000000000000000022";
    int macPort = FreePort(), winPort;
    do winPort = FreePort(); while (winPort == macPort);
    var macStore = new SettingsStore(Path.Combine(root, "clipped-mac"));
    var winStore = new SettingsStore(Path.Combine(root, "clipped-win"));
    macStore.Save(new AppSettings { DeviceId = macId, Name = "Retina Mac", ListenPort = macPort });
    winStore.Save(new AppSettings { DeviceId = winId, Name = "Windows", ListenPort = winPort });
    var macPlatform = new FakePlatform("macos",
        new DisplayInfo("retina", 0, 0, 2000, 1200, 2, 2000, 1200));
    var winPlatform = new FakePlatform("windows");
    await using var mac = new ShareConService(macPlatform, macStore, false);
    await using var win = new ShareConService(winPlatform, winStore, false);
    mac.Start(); win.Start();
    string code = JsonSerializer.SerializeToElement(win.GeneratePairCode()).GetProperty("code").GetString()!;
    await mac.PairAsync($"127.0.0.1:{winPort}", code);
    await Until(() => CanControlPointer(mac, winId) &&
        ReadPeerLayout(win, macId) == (-1000, 0), "Retina Mac pairing and layout");
    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // On Retina, the last reachable Quartz location can map to physical x=1998.
    // It remains pinned there while CGEvent's physical movement delta is positive.
    macPlatform.Emit(new(InputKind.Move, 1998, 600, 0, 0, 0, now));
    macPlatform.Emit(new(InputKind.Move, 1998, 600, 2, 0, 0, now));
    await Until(() => macPlatform.RemoteActive && winPlatform.Received.Any(e => e.Kind == InputKind.Move),
        "Mac right edge while absolute cursor is pinned");
    macPlatform.Emit(new(InputKind.Move, 1998, 600, -20, 0, 0, now));
    await Until(() => !macPlatform.RemoteActive, "Mac right edge return");

    mac.UpdateLayout(winId, -1000, 0);
    await Until(() => ReadPeerLayout(win, macId) == (1000, 0), "left layout sync");
    macPlatform.Emit(new(InputKind.Move, 0, 600, 0, 0, 0, now));
    macPlatform.Emit(new(InputKind.Move, 0, 600, -2, 0, 0, now));
    await Until(() => macPlatform.RemoteActive && winPlatform.Received.Any(e =>
        e.Kind == InputKind.Move && e.X >= 999), "Mac left edge while absolute cursor is pinned");
    macPlatform.Emit(new(InputKind.Move, 0, 600, 20, 0, 0, now));
    await Until(() => !macPlatform.RemoteActive, "Mac left edge return");

    mac.UpdateLayout(winId, 0, -800);
    await Until(() => ReadPeerLayout(win, macId) == (0, 800), "top layout sync");
    macPlatform.Emit(new(InputKind.Move, 1000, 0, 0, 0, 0, now));
    macPlatform.Emit(new(InputKind.Move, 1000, 0, 0, -2, 0, now));
    await Until(() => macPlatform.RemoteActive && winPlatform.Received.Any(e =>
        e.Kind == InputKind.Move && e.Y >= 799), "Mac top edge while absolute cursor is pinned");
    macPlatform.Emit(new(InputKind.Move, 1000, 0, 0, 20, 0, now));
    await Until(() => !macPlatform.RemoteActive, "Mac top edge return");

    mac.UpdateLayout(winId, 0, 600);
    await Until(() => ReadPeerLayout(win, macId) == (0, -600), "bottom layout sync");
    macPlatform.Emit(new(InputKind.Move, 1000, 1198, 0, 0, 0, now));
    macPlatform.Emit(new(InputKind.Move, 1000, 1198, 0, 2, 0, now));
    await Until(() => macPlatform.RemoteActive && winPlatform.Received.Any(e =>
        e.Kind == InputKind.Move && e.Y == 0), "Mac bottom edge while absolute cursor is pinned");
    Console.WriteLine("PASS: Retina Mac clipped right, left, top, and bottom edges switch to Windows");
}

static async Task TestCapabilityRenegotiation(string root)
{
    const string macId = "00000000000000000000000000000031";
    const string winId = "00000000000000000000000000000032";
    int macPort = FreePort(), winPort;
    do winPort = FreePort(); while (winPort == macPort);
    var macStore = new SettingsStore(Path.Combine(root, "permission-mac"));
    var winStore = new SettingsStore(Path.Combine(root, "permission-win"));
    macStore.Save(new AppSettings { DeviceId = macId, Name = "Mac", ListenPort = macPort });
    winStore.Save(new AppSettings { DeviceId = winId, Name = "Windows", ListenPort = winPort });
    var macPlatform = new FakePlatform("macos", captureAllowed: false);
    var winPlatform = new FakePlatform("windows");
    await using var mac = new ShareConService(macPlatform, macStore, false);
    await using var win = new ShareConService(winPlatform, winStore, false);
    mac.Start(); win.Start();
    string code = JsonSerializer.SerializeToElement(win.GeneratePairCode()).GetProperty("code").GetString()!;
    await mac.PairAsync($"127.0.0.1:{winPort}", code);
    await Until(() => IsConnected(mac, winId) && IsConnected(win, macId), "pair before Mac capture permission");
    Check(!CanControlPointer(mac, winId), "Mac cannot control with negotiated capture=false");

    macPlatform.SetCapturePermission(true);
    mac.RequestPermissions();
    await Until(() => CanControlPointer(mac, winId) && IsConnected(win, macId),
        "Mac capture grant causes authenticated renegotiation", 8);

    winPlatform.SetInjectPermission(false);
    win.RequestPermissions();
    await Until(() => IsConnected(mac, winId) && !CanControlPointer(mac, winId),
        "Windows receive loss causes renegotiation", 8);
    winPlatform.SetInjectPermission(true);
    win.RequestPermissions();
    await Until(() => CanControlPointer(mac, winId) && IsConnected(win, macId),
        "Windows receive grant restores Mac control", 8);

    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    macPlatform.Emit(new(InputKind.Move, 999, 400, 0, 0, 0, now));
    macPlatform.Emit(new(InputKind.Move, 999, 400, 1, 0, 0, now));
    await Until(() => macPlatform.RemoteActive && winPlatform.Received.Any(e => e.Kind == InputKind.Move),
        "Mac physical mouse crosses after permission renegotiation");
    Console.WriteLine("PASS: Mac capture and Windows receive permission changes renegotiate live sessions");
}

static async Task TestOwnershipContention(string root)
{
    const string aId = "00000000000000000000000000000041";
    const string bId = "00000000000000000000000000000042";
    const string cId = "00000000000000000000000000000043";
    var used = new HashSet<int>();
    int Port() { int p; do p = FreePort(); while (!used.Add(p)); return p; }
    int aPort = Port(), bPort = Port(), cPort = Port();
    var aStore = new SettingsStore(Path.Combine(root, "owner-a"));
    var bStore = new SettingsStore(Path.Combine(root, "owner-b"));
    var cStore = new SettingsStore(Path.Combine(root, "owner-c"));
    aStore.Save(new AppSettings { DeviceId = aId, ListenPort = aPort });
    bStore.Save(new AppSettings { DeviceId = bId, ListenPort = bPort });
    cStore.Save(new AppSettings { DeviceId = cId, ListenPort = cPort });
    var aPlatform = new FakePlatform("macos");
    var bPlatform = new FakePlatform("windows");
    var cPlatform = new FakePlatform("windows");
    await using var a = new ShareConService(aPlatform, aStore, false);
    await using var b = new ShareConService(bPlatform, bStore, false);
    await using var c = new ShareConService(cPlatform, cStore, false);
    a.Start(); b.Start(); c.Start();
    string code = JsonSerializer.SerializeToElement(b.GeneratePairCode()).GetProperty("code").GetString()!;
    await a.PairAsync($"127.0.0.1:{bPort}", code);
    code = JsonSerializer.SerializeToElement(b.GeneratePairCode()).GetProperty("code").GetString()!;
    await c.PairAsync($"127.0.0.1:{bPort}", code);
    await Until(() => IsConnected(b, aId) && IsConnected(b, cId), "three-way sessions");

    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    aPlatform.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    aPlatform.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => aPlatform.RemoteActive && bPlatform.InboundActive &&
        IncomingControllerId(b) == aId, "first inbound controller owns Windows");
    aPlatform.Emit(new(InputKind.KeyDown, 0, 0, 0, 0, 0x04, now));
    await Until(() => bPlatform.Received.Any(e => e.Kind == InputKind.KeyDown && e.Code == 0x04),
        "owner key reaches receiver");

    // The receiver's own physical input must never become outbound control
    // while an inbound peer owns its desktop.
    bPlatform.Emit(new(InputKind.Move, 0, 400, -10, 0, 0, now));
    bPlatform.Emit(new(InputKind.KeyDown, 0, 0, 0, 0, 0x08, now));
    Check(!bPlatform.RemoteActive && IncomingControllerId(b) == aId,
        "receiver physical input does not fight its inbound owner");

    // A second controller tries to claim the same desktop. Its held key is
    // replayed after crossing, but must never be injected on B.
    cPlatform.Emit(new(InputKind.KeyDown, 0, 0, 0, 0, 0x07, now));
    cPlatform.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    cPlatform.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => PeerBusy(c, bId) && !cPlatform.RemoteActive,
        "second controller receives busy and returns home");
    Check(!bPlatform.Received.Any(e => e.Kind == InputKind.KeyDown && e.Code == 0x07) &&
        IncomingControllerId(b) == aId, "busy receiver rejects every event from second controller");
    cPlatform.Emit(new(InputKind.KeyUp, 0, 0, 0, 0, 0x07, now));

    aPlatform.Emit(new(InputKind.KeyUp, 0, 0, 0, 0, 0x04, now));
    aPlatform.Emit(new(InputKind.Move, 1005, 400, -60, 0, 0, now));
    await Until(() => !aPlatform.RemoteActive && !bPlatform.InboundActive &&
        !PeerBusy(c, bId), "owner release announces availability to blocked peer");
    cPlatform.Emit(new(InputKind.Move, 995, 400, 0, 0, 0, now));
    cPlatform.Emit(new(InputKind.Move, 1005, 400, 10, 0, 0, now));
    await Until(() => cPlatform.RemoteActive && bPlatform.InboundActive &&
        IncomingControllerId(b) == cId, "blocked peer gains ownership after release");

    int releasesBeforeUnrelatedClose = bPlatform.ReleaseCount;
    b.Disconnect(aId);
    await Until(() => !IsConnected(b, aId), "unrelated session closes");
    Check(bPlatform.InboundActive && IncomingControllerId(b) == cId &&
        bPlatform.ReleaseCount == releasesBeforeUnrelatedClose,
        "unrelated disconnect does not release active owner's held state");

    int releasesBeforeEmergency = bPlatform.ReleaseCount;
    bPlatform.FailNextRelease(); // Simulate SendInput failing during pressed-key cleanup.
    bPlatform.TriggerEmergency();
    await Until(() => !bPlatform.InboundActive && !cPlatform.RemoteActive &&
        !IsConnected(b, cId), "receiver emergency releases owner and disconnects");
    Check(bPlatform.ReleaseCount > releasesBeforeEmergency,
        "receiver emergency retries injected-state cleanup after a failed release");
    Console.WriteLine("PASS: one inbound owner, denied controller returns, availability retry, unrelated close isolation, emergency release despite injection failure");
}

static async Task TestPairAttemptLimit(string root)
{
    const string aId = "00000000000000000000000000000051";
    const string bId = "00000000000000000000000000000052";
    int aPort = FreePort(), bPort;
    do bPort = FreePort(); while (bPort == aPort);
    var aStore = new SettingsStore(Path.Combine(root, "attempt-a"));
    var bStore = new SettingsStore(Path.Combine(root, "attempt-b"));
    aStore.Save(new AppSettings { DeviceId = aId, ListenPort = aPort });
    bStore.Save(new AppSettings { DeviceId = bId, ListenPort = bPort });
    await using var a = new ShareConService(new FakePlatform("windows"), aStore, false);
    await using var b = new ShareConService(new FakePlatform("macos"), bStore, false);
    a.Start(); b.Start();
    string code = JsonSerializer.SerializeToElement(b.GeneratePairCode()).GetProperty("code").GetString()!;
    Check(code.Length == 5 && code.All(ch => ch is >= '0' and <= '9'), "pair code has five ASCII digits");
    string wrongCode = code == "00000" ? "00001" : "00000";
    for (int i = 0; i < 5; i++)
    {
        bool failed = false;
        try { await a.PairAsync($"127.0.0.1:{bPort}", wrongCode); }
        catch { failed = true; }
        Check(failed, "incorrect code rejected at attempt " + (i + 1));
    }
    var status = JsonSerializer.SerializeToElement(b.Status());
    Check(status.GetProperty("pairCode").ValueKind == JsonValueKind.Null,
        "exhausted pair code is hidden from the UI");
    bool sixthFailed = false;
    try { await a.PairAsync($"127.0.0.1:{bPort}", code); }
    catch { sixthFailed = true; }
    Check(sixthFailed && bStore.Load().Peers.Count == 0 && aStore.Load().Peers.Count == 0,
        "correct sixth guess is rejected before pairing commits");

    string freshCode = JsonSerializer.SerializeToElement(b.GeneratePairCode()).GetProperty("code").GetString()!;
    await a.PairAsync($"127.0.0.1:{bPort}", freshCode);
    await Until(() => IsConnected(a, bId) && IsConnected(b, aId),
        "regenerated pair code resets bounded attempt budget");
    Console.WriteLine("PASS: five-digit code, five-attempt limit, UI exhaustion, regeneration");
}

static async Task TestConcurrentPairCommit(string root)
{
    const string aId = "00000000000000000000000000000061";
    const string bId = "00000000000000000000000000000062";
    const string cId = "00000000000000000000000000000063";
    var used = new HashSet<int>();
    int Port() { int p; do p = FreePort(); while (!used.Add(p)); return p; }
    int aPort = Port(), bPort = Port(), cPort = Port();
    var aStore = new SettingsStore(Path.Combine(root, "commit-a"));
    var bStore = new SettingsStore(Path.Combine(root, "commit-b"));
    var cStore = new SettingsStore(Path.Combine(root, "commit-c"));
    aStore.Save(new AppSettings { DeviceId = aId, ListenPort = aPort });
    bStore.Save(new AppSettings { DeviceId = bId, ListenPort = bPort });
    cStore.Save(new AppSettings { DeviceId = cId, ListenPort = cPort });
    await using var a = new ShareConService(new FakePlatform("windows"), aStore, false);
    await using var b = new ShareConService(new FakePlatform("macos"), bStore, false);
    await using var c = new ShareConService(new FakePlatform("windows"), cStore, false);
    a.Start(); b.Start(); c.Start();
    string code = JsonSerializer.SerializeToElement(b.GeneratePairCode()).GetProperty("code").GetString()!;
    async Task<bool> TryPair(ShareConService candidate)
    {
        try { await candidate.PairAsync($"127.0.0.1:{bPort}", code); return true; }
        catch { return false; }
    }
    bool[] results = await Task.WhenAll(TryPair(a), TryPair(c));
    Check(results.Count(success => success) == 1, "one-use code has exactly one committed winner");
    string winnerId = results[0] ? aId : cId;
    var winnerStore = results[0] ? aStore : cStore;
    var loserStore = results[0] ? cStore : aStore;
    await Until(() => IsConnected(b, winnerId), "winning pair session established");
    Check(bStore.Load().Peers.Count == 1 && bStore.Load().Peers.Single().DeviceId == winnerId &&
        winnerStore.Load().Peers.Count == 1 && loserStore.Load().Peers.Count == 0,
        "encrypted commit acknowledgement prevents asymmetric local save");
    Console.WriteLine("PASS: concurrent pairing commits once and rejected client saves no peer");
}

sealed class FakePlatform(string id, DisplayInfo? display = null,
    bool captureAllowed = true, bool injectAllowed = true) : IInputPlatform
{
    private Action<InputEvent>? _onInput;
    private int _remote;
    private int _inbound;
    private int _releases;
    private int _failNextRelease;
    private int _captureAllowed = captureAllowed ? 1 : 0;
    private int _injectAllowed = injectAllowed ? 1 : 0;
    private readonly DisplayInfo _display = display ?? new("fake", 0, 0, 1000, 800, 1, 1000, 800);
    public string PlatformId => id;
    public string? RuntimeError => null;
    public bool HasCapturePermission => Volatile.Read(ref _captureAllowed) != 0;
    public bool HasInjectPermission => Volatile.Read(ref _injectAllowed) != 0;
    public void SetCapturePermission(bool value) => Volatile.Write(ref _captureAllowed, value ? 1 : 0);
    public void SetInjectPermission(bool value) => Volatile.Write(ref _injectAllowed, value ? 1 : 0);
    public bool RemoteActive => Volatile.Read(ref _remote) != 0;
    public bool InboundActive => Volatile.Read(ref _inbound) != 0;
    public int ReleaseCount => Volatile.Read(ref _releases);
    public void FailNextRelease() => Volatile.Write(ref _failNextRelease, 1);
    public ConcurrentQueue<InputEvent> Received { get; } = new();
    public event Action? EmergencyRequested;
    public void TriggerEmergency() => EmergencyRequested?.Invoke();
    public IReadOnlyList<DisplayInfo> GetDisplays() => [_display];
    public void RequestPermissions() { }
    public void StartCapture(Action<InputEvent> onInput)
    {
        if (!HasCapturePermission) throw new UnauthorizedAccessException("Fake capture unavailable");
        _onInput = onInput;
    }
    public void StopCapture() => _onInput = null;
    public void Emit(InputEvent input) => _onInput?.Invoke(input);
    public void Inject(InputEvent input) => Received.Enqueue(input);
    public void ReleaseAll()
    {
        Interlocked.Increment(ref _releases);
        if (Interlocked.Exchange(ref _failNextRelease, 0) != 0)
            throw new InvalidOperationException("Simulated SendInput release failure");
    }
    public void SetRemoteActive(bool active) => Volatile.Write(ref _remote, active ? 1 : 0);
    public void SetInboundControlActive(bool active) => Volatile.Write(ref _inbound, active ? 1 : 0);
}
