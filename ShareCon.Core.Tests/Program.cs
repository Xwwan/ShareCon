using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShareCon.Core;

int passed = 0;
await Run("input wire format", () =>
{
    var input = new InputEvent(InputKind.Wheel, 301.25, 728.5, -1.5, 3.25, 0, 1732640000000);
    Equal(input, InputEvent.Decode(input.Encode()));
    Throws<InvalidDataException>(() => InputEvent.Decode(new byte[5]));
    var invalidCoordinate = input.Encode();
    BitConverter.GetBytes(double.NaN).CopyTo(invalidCoordinate, 1);
    Throws<InvalidDataException>(() => InputEvent.Decode(invalidCoordinate));
    var invalidKey = new InputEvent(InputKind.KeyDown, 0, 0, 0, 0, 0, 1);
    Throws<InvalidDataException>(() => invalidKey.Encode());
    return Task.CompletedTask;
});
await Run("pairing code is exactly five ASCII digits", () =>
{
    for (int i = 0; i < 1000; i++)
    {
        string code = PairingCode.Generate();
        Equal(5, code.Length);
        Check(code.All(c => c is >= '0' and <= '9'));
        PairingCode.Validate(code);
    }
    PairingCode.Validate("00000");
    PairingCode.Validate("99999");
    foreach (string invalid in new[] { "", "1234", "123456", "12 34", "１２３４５", "-1234", "12345\n" })
        Throws<FormatException>(() => PairingCode.Validate(invalid));
    return Task.CompletedTask;
});
await Run("directional capability negotiation", () =>
{
    var a = new DeviceCapabilities(true, true, true, true, false, false);
    var b = new DeviceCapabilities(false, true, true, false, true, false);
    var n = NegotiatedCapabilities.Negotiate(a, b);
    Check(n.LocalToRemote.Pointer);
    Check(!n.LocalToRemote.Keyboard);
    Check(!n.RemoteToLocal.Any);
    return Task.CompletedTask;
});
await Run("different resolution and scale mapping", () =>
{
    var t = new ScreenTopology(new[]
    {
        new ScreenNode("a", "a", 0, 0, 1920, 1080, 1920, 1080),
        new ScreenNode("b", "b", 1920, 0, 1440, 900, 2880, 1800)
    });
    var state = new SwitchStateMachine(t, "a", 1915, 540);
    var step = state.Move(10, 0);
    Check(step.Switched && step.IsRemote && step.DeviceId == "b");
    Near(10, step.PixelX, 1);
    Near(1080, step.PixelY, 1);
    step = state.Move(-10, 0);
    Check(step.Switched && !step.IsRemote && step.DeviceId == "a");
    Near(1915, step.PixelX, 1);
    Near(540, step.PixelY, 1);
    step = state.ReturnHome();
    Check(!step.IsRemote);
    Near(1915, step.PixelX, 1);
    Near(540, step.PixelY, 1);
    return Task.CompletedTask;
});
await Run("forced return restores last home edge", () =>
{
    var topology = new ScreenTopology(new[]
    {
        new ScreenNode("home", "home", 0, 0, 1000, 800, 1000, 800),
        new ScreenNode("right", "right", 1000, 0, 1000, 800, 1000, 800),
        new ScreenNode("left", "left", -1000, 0, 1000, 800, 1000, 800)
    });
    var state = new SwitchStateMachine(topology, "home", 995, 231);
    Check(state.Move(15, 0).IsRemote);
    state.Move(100, 200); // A forced return must use the home exit edge, not the remote position.
    var returned = state.ReturnHome();
    Check(returned.Switched && !returned.IsRemote);
    Near(999, returned.PixelX, 0.1);
    Near(231, returned.PixelY, 0.1);

    state.SetLocalPosition(3, 333);
    Check(state.Move(-8, 0).IsRemote);
    returned = state.ReturnHome();
    Near(0, returned.PixelX, 0.1);
    Near(333, returned.PixelY, 0.1);
    return Task.CompletedTask;
});
await Run("exact left and top edges switch", () =>
{
    var topology = new ScreenTopology(new[]
    {
        new ScreenNode("home", "home", 0, 0, 100, 100, 100, 100),
        new ScreenNode("left", "left", -100, 0, 100, 100, 100, 100),
        new ScreenNode("top", "top", 0, -100, 100, 100, 100, 100)
    });
    var left = new SwitchStateMachine(topology, "home", 1, 50).Move(-1, 0);
    Check(left.Switched && left.DeviceId == "left");
    Near(99, left.PixelX, 0.1);
    var top = new SwitchStateMachine(topology, "home", 50, 1).Move(0, -1);
    Check(top.Switched && top.DeviceId == "top");
    Near(99, top.PixelY, 0.1);
    return Task.CompletedTask;
});
await Run("gap does not switch", () =>
{
    var t = new ScreenTopology(new[]
    {
        new ScreenNode("a", "a", 0, 0, 100, 100, 100, 100),
        new ScreenNode("b", "b", 110, 0, 100, 100, 100, 100)
    });
    var state = new SwitchStateMachine(t, "a", 99, 50);
    var step = state.Move(20, 0);
    Check(!step.Switched && !step.IsRemote);
    Near(99, step.PixelX, 0.1);
    return Task.CompletedTask;
});
await Run("paired channel, reconnect, replay and tamper", async () =>
{
    string code = PairingCode.Generate();
    var (leftTcp, rightTcp) = await TcpPair();
    await using (var left = new RecordingStream(leftTcp.GetStream()))
    await using (var right = new RecordingStream(rightTcp.GetStream()))
    {
        left.RecordWrites = true;
        right.RecordWrites = true;
        var serverTask = SecureChannel.PairAsServerAsync(right, Hello("right"), code);
        var clientTask = SecureChannel.PairAsClientAsync(left, Hello("left"), code);
        var client = await clientTask;
        var server = await serverTask;
        Equal("right", client.Remote.DeviceId);
        Equal("left", server.Remote.DeviceId);
        Equal(32, client.SharedSecret.Length);
        Check(client.SharedSecret.SequenceEqual(server.SharedSecret));
        Check(!client.SharedSecret.SequenceEqual(SHA256.HashData(Encoding.ASCII.GetBytes(code))));
        Equal(4, left.Captured.Count); // offer and client proof, each written as header + JSON
        Equal(4, right.Captured.Count); // challenge and server acknowledgement
        byte[][] pairWrites = left.Captured.Select(x => x.ToArray()).ToArray();
        using (var challenge = JsonDocument.Parse(right.Captured[1]))
        {
            Check(!challenge.RootElement.TryGetProperty("Proof", out _));
            Check(!challenge.RootElement.TryGetProperty("Verifier", out _));
            var payload = challenge.RootElement.GetProperty("Payload");
            Check(!payload.TryGetProperty("Code", out _));
            Check(!payload.TryGetProperty("Verifier", out _));
            Equal(Protocol.Version, payload.GetProperty("Version").GetInt32());
            Equal("pair-srp6a-sha256", payload.GetProperty("Mode").GetString());
        }
        var input = new InputEvent(InputKind.KeyDown, 0, 0, 0, 0, 0x04,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        left.Captured.Clear();
        await client.Channel.SendInputAsync(input);
        Equal(input, (await server.Channel.ReceiveAsync()).ReadInput());
        byte[] wire = left.Captured.SelectMany(x => x).ToArray();
        await left.Inner.WriteAsync(wire);
        await ThrowsAsync<AuthenticationException>(async () => await server.Channel.ReceiveAsync());
        wire[4] = 1; // expected next sequence, but authentication tag still binds old sequence
        await left.Inner.WriteAsync(wire);
        await ThrowsAsync<CryptographicException>(async () => await server.Channel.ReceiveAsync());
        await client.Channel.DisposeAsync();
        await server.Channel.DisposeAsync();

        var (againLeft, againRight) = await TcpPair();
        using (againLeft) using (againRight)
        {
            var serverReconnect = SecureChannel.ConnectAsServerAsync(againRight.GetStream(),
                Hello("right"), server.SharedSecret);
            var clientReconnect = SecureChannel.ConnectAsClientAsync(againLeft.GetStream(),
                Hello("left"), client.SharedSecret, "right");
            var c = await clientReconnect;
            var s = await serverReconnect;
            await c.Channel.SendControlAsync(new { Kind = "ping", Number = 7 });
            var message = (await s.Channel.ReceiveAsync()).ReadControl<Ping>();
            Equal("ping", message.Kind);
            Equal(7, message.Number);
            await c.Channel.DisposeAsync();
            await s.Channel.DisposeAsync();
        }

        // Replaying a recorded offer and client proof against a fresh salt/B must fail.
        var (replayLeft, replayRight) = await TcpPair();
        using (replayLeft) using (replayRight)
        {
            var replayServer = SecureChannel.PairAsServerAsync(replayRight.GetStream(), Hello("right"), code);
            await replayLeft.GetStream().WriteAsync(pairWrites[0]);
            await replayLeft.GetStream().WriteAsync(pairWrites[1]);
            await replayLeft.GetStream().WriteAsync(pairWrites[2]);
            await replayLeft.GetStream().WriteAsync(pairWrites[3]);
            await ThrowsAsync<AuthenticationException>(async () => await replayServer);
        }
    }
    leftTcp.Dispose();
    rightTcp.Dispose();
});
await Run("wrong pairing code rejected", async () =>
{
    var (left, right) = await TcpPair();
    using (left) using (right)
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
    {
        const string serverCode = "01234";
        const string clientCode = "56789";
        var serverTask = SecureChannel.PairAsServerAsync(right.GetStream(), Hello("right"),
            serverCode, timeout.Token);
        await ThrowsAsync<AuthenticationException>(async () => await SecureChannel.PairAsClientAsync(
            left.GetStream(), Hello("left"), clientCode, timeout.Token));
        await ThrowsAsync<AuthenticationException>(async () => await serverTask);
    }
});
await Run("pairing rejects invalid SRP public value", async () =>
{
    var (left, right) = await TcpPair();
    using (left) using (right)
    {
        var serverTask = SecureChannel.PairAsServerAsync(right.GetStream(), Hello("right"), "12345");
        byte[] offer = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = Protocol.Version,
            Mode = "pair-srp6a-sha256",
            Hello = Hello("left"),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            PublicKey = Convert.ToBase64String(new byte[256])
        });
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, offer.Length);
        await left.GetStream().WriteAsync(length);
        await left.GetStream().WriteAsync(offer);
        await ThrowsAsync<AuthenticationException>(async () => await serverTask);
    }
});
await Run("pairing rejects tampered challenge salt", async () =>
{
    var (left, right) = await TcpPair();
    using (left) using (right)
    await using (var serverWire = new RecordingStream(right.GetStream()))
    {
        bool tampered = false;
        serverWire.RewriteWrite = bytes =>
        {
            byte[] marker = "\"Salt\":\""u8.ToArray();
            int start = bytes.AsSpan().IndexOf(marker);
            if (start < 0) return bytes;
            byte[] changed = bytes.ToArray();
            int digit = start + marker.Length;
            changed[digit] = changed[digit] == (byte)'A' ? (byte)'B' : (byte)'A';
            tampered = true;
            return changed;
        };
        var serverTask = SecureChannel.PairAsServerAsync(serverWire, Hello("right"), "12345");
        var clientTask = SecureChannel.PairAsClientAsync(left.GetStream(), Hello("left"), "12345");
        await ThrowsAsync<AuthenticationException>(async () => await clientTask);
        await ThrowsAsync<AuthenticationException>(async () => await serverTask);
        Check(tampered);
    }
});
await Run("LAN discovery filters announcements and expires stale devices", async () =>
{
    using var reserved = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    int port = ((IPEndPoint)reserved.Client.LocalEndPoint!).Port;
    reserved.Dispose();
    await using var discovery = new LanDiscovery(Hello("self"), port,
        TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(500));
    discovery.Start();
    using var sender = new UdpClient(AddressFamily.InterNetwork);
    var destination = new IPEndPoint(IPAddress.Loopback, port);
    async Task Send(object message) =>
        await sender.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), destination);

    await sender.SendAsync(new byte[1300], destination);
    await sender.SendAsync("{broken"u8.ToArray(), destination);
    await Send(new { Version = 99, Hello = Hello("wrong-version") });
    await Send(new { Version = LanDiscovery.DiscoveryVersion, Hello = Hello("self") });
    await Send(new { Version = LanDiscovery.DiscoveryVersion,
        Hello = Hello("bad-name") with { Name = "bad\nname" } });

    var peer = Hello("peer") with { Name = "Mac Studio", PlatformId = "macos", ListenPort = 47007 };
    await Send(new { Version = LanDiscovery.DiscoveryVersion, Hello = peer });
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
    {
        while (!discovery.Snapshot().Any(d => d.DeviceId == "peer"))
        {
            await Task.Delay(20, timeout.Token);
        }
    }
    var found = discovery.Snapshot();
    Equal(1, found.Count);
    Equal("Mac Studio", found[0].Name);
    Equal("macos", found[0].PlatformId);
    Equal("127.0.0.1", found[0].Address);
    Equal(47007, found[0].Port);
    Check(found[0].Capabilities.Pointer);

    await Send(new { Version = LanDiscovery.DiscoveryVersion,
        Hello = peer with { Name = "Renamed Mac", ListenPort = 47008 } });
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
    {
        while (discovery.Snapshot().FirstOrDefault()?.Port != 47008)
        {
            await Task.Delay(20, timeout.Token);
        }
    }
    Equal("Renamed Mac", discovery.Snapshot().Single().Name);
    await Task.Delay(650);
    Equal(0, discovery.Snapshot().Count);
});
Console.WriteLine($"PASS: {passed} core tests");
if (args.Contains("--benchmark", StringComparer.Ordinal)) await Benchmark();

static DeviceHello Hello(string id) => new(id, id, 1920, 1080, 1,
    new DeviceCapabilities(true, true, true, true, false, false), "windows");

static async Task<(TcpClient left, TcpClient right)> TcpPair()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var left = new TcpClient();
    Task connecting = left.ConnectAsync(IPAddress.Loopback, port);
    TcpClient right = await listener.AcceptTcpClientAsync();
    await connecting;
    left.NoDelay = true;
    right.NoDelay = true;
    listener.Stop();
    return (left, right);
}

async Task Run(string name, Func<Task> test)
{
    await test();
    Console.WriteLine($"PASS: {name}");
    passed++;
}

static void Check(bool value)
{
    if (!value) throw new Exception("Assertion failed");
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Expected {expected}, got {actual}");
}

static void Near(double expected, double actual, double tolerance)
{
    if (Math.Abs(expected - actual) > tolerance)
        throw new Exception($"Expected about {expected}, got {actual}");
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static async Task Benchmark()
{
    const int warmup = 100;
    const int samples = 10000;
    var (leftTcp, rightTcp) = await TcpPair();
    using (leftTcp) using (rightTcp)
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        var serverTask = SecureChannel.ConnectAsServerAsync(rightTcp.GetStream(), Hello("right"), secret);
        var clientTask = SecureChannel.ConnectAsClientAsync(leftTcp.GetStream(), Hello("left"), secret, "right");
        var client = await clientTask;
        var server = await serverTask;
        Task echo = Task.Run(async () =>
        {
            for (int i = 0; i < warmup + samples; i++)
            {
                var item = (await server.Channel.ReceiveAsync()).ReadInput();
                await server.Channel.SendInputAsync(item);
            }
        });
        var process = Process.GetCurrentProcess();
        double[] durations = new double[samples];
        long firstWorkingSet = 0;
        TimeSpan firstCpu = default;
        long firstTicks = 0;
        for (int i = 0; i < warmup + samples; i++)
        {
            if (i == warmup)
            {
                process.Refresh();
                firstWorkingSet = process.WorkingSet64;
                firstCpu = process.TotalProcessorTime;
                firstTicks = Stopwatch.GetTimestamp();
            }
            var item = new InputEvent(InputKind.Move, i, i, 1, 1, 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            long start = Stopwatch.GetTimestamp();
            await client.Channel.SendInputAsync(item);
            var returned = (await client.Channel.ReceiveAsync()).ReadInput();
            Equal(item, returned);
            if (i >= warmup)
                durations[i - warmup] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        await echo;
        double wallMs = Stopwatch.GetElapsedTime(firstTicks).TotalMilliseconds;
        process.Refresh();
        double cpuPercentOneCore = (process.TotalProcessorTime - firstCpu).TotalMilliseconds / wallMs * 100;
        long finalWorkingSet = process.WorkingSet64;
        Array.Sort(durations);
        Console.WriteLine("CORE BENCH: Windows loopback AES-GCM TCP echo, not OS input latency");
        Console.WriteLine($"CORE BENCH: {samples} frames, RTT p50={durations[(int)(samples * .50)]:F3} ms, " +
            $"p95={durations[(int)(samples * .95)]:F3} ms, max={durations[^1]:F3} ms");
        Console.WriteLine($"CORE BENCH: CPU={cpuPercentOneCore:F1}% of one logical core, " +
            $"working set start={firstWorkingSet / 1024.0 / 1024:F1} MiB, " +
            $"end={finalWorkingSet / 1024.0 / 1024:F1} MiB, elapsed={wallMs:F0} ms");
        await client.Channel.DisposeAsync();
        await server.Channel.DisposeAsync();
    }
}

internal sealed record Ping(string Kind, int Number);

internal sealed class RecordingStream(Stream inner) : Stream
{
    public Stream Inner => inner;
    public bool RecordWrites { get; set; }
    public Func<byte[], byte[]>? RewriteWrite { get; set; }
    public List<byte[]> Captured { get; } = new();
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        byte[] bytes = buffer.ToArray();
        if (RewriteWrite is not null) bytes = RewriteWrite(bytes);
        if (RecordWrites) Captured.Add(bytes.ToArray());
        await inner.WriteAsync(bytes, cancellationToken);
    }
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    public override ValueTask DisposeAsync() => inner.DisposeAsync();
}
