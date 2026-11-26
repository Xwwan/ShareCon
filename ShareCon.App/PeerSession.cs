using System.Collections.Generic;
using System.Net.Sockets;
using System.Text.Json;
using ShareCon.Core;

namespace ShareCon.App;

/// <summary>A pairwise position: the receiver is at (X,Y) in the writer's layout.</summary>
public sealed record LayoutUpdate(int Version, double X, double Y, long Revision, string WriterId)
{
    public const int CurrentVersion = 1;

    public void Validate()
    {
        if (Version != CurrentVersion || !double.IsFinite(X) || !double.IsFinite(Y) ||
            Math.Abs(X) > 100000 || Math.Abs(Y) > 100000 || Revision < 1 || Revision == long.MaxValue ||
            string.IsNullOrWhiteSpace(WriterId) || WriterId.Length > 128 ||
            WriterId.Any(char.IsControl))
            throw new InvalidDataException("Invalid layout update");
    }
}

/// <summary>Authenticated, ordered control of one receiver's input lease.</summary>
public sealed record OwnershipUpdate(int Version, string Action)
{
    public const int CurrentVersion = 1;
    public const string Release = "release";
    public const string Busy = "busy";
    public const string Available = "available";

    public void Validate()
    {
        if (Version != CurrentVersion || Action is not (Release or Busy or Available))
            throw new InvalidDataException("Invalid ownership update");
    }
}

/// <summary>One authenticated connection. A dedicated worker sends input; the hook never performs I/O.</summary>
public sealed class PeerSession : IDisposable
{
    private readonly record struct Outbound(InputEvent? Input, LayoutUpdate? Layout,
        OwnershipUpdate? Ownership);
    private readonly TcpClient _client;
    private readonly SecureChannel _channel;
    private readonly Action<PeerSession, InputEvent> _onInput;
    private readonly Action<PeerSession, LayoutUpdate> _onLayout;
    private readonly Action<PeerSession, OwnershipUpdate> _onOwnership;
    private readonly Action<PeerSession> _onClosed;
    private readonly object _queueLock = new();
    private readonly Queue<Outbound> _reliable = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private InputEvent? _latestMove;
    private int _closed;
    private long _lastReceive = Environment.TickCount64;
    private long _lastPing = Environment.TickCount64;
    private Task? _sendTask;

    public PeerSession(TcpClient client, ChannelHandshake handshake,
        DeviceCapabilities localCapabilities,
        Action<PeerSession, InputEvent> onInput,
        Action<PeerSession, LayoutUpdate> onLayout,
        Action<PeerSession, OwnershipUpdate> onOwnership,
        Action<PeerSession> onClosed)
    {
        _client = client;
        _channel = handshake.Channel;
        Remote = handshake.Remote;
        Capabilities = handshake.Capabilities;
        LocalCapabilities = localCapabilities;
        _onInput = onInput;
        _onLayout = onLayout;
        _onOwnership = onOwnership;
        _onClosed = onClosed;
        _client.NoDelay = true;
    }

    public DeviceHello Remote { get; }
    public NegotiatedCapabilities Capabilities { get; }
    public DeviceCapabilities LocalCapabilities { get; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public void Start()
    {
        _sendTask = Task.Run(SendLoopAsync);
        _ = Task.Run(ReceiveLoopAsync);
    }

    public bool QueueInput(InputEvent input)
    {
        if (IsClosed) return false;
        if (!Allows(Capabilities.LocalToRemote, input)) return false;
        lock (_queueLock)
        {
            if (IsClosed) return false;
            if (input.Kind == InputKind.Move) _latestMove = input;
            else
            {
                if (_latestMove is { } move) { _reliable.Enqueue(new(move, null, null)); _latestMove = null; }
                _reliable.Enqueue(new(input, null, null));
            }
            // Never drop a key-up or mouse-up. Close instead; the receiver releases all presses.
            if (_reliable.Count > 4096) { Close(); return false; }
            if (_signal.CurrentCount == 0) _signal.Release();
        }
        return true;
    }

    public bool QueueLayout(LayoutUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        update.Validate();
        if (IsClosed) return false;
        lock (_queueLock)
        {
            if (IsClosed) return false;
            // Preserve input order across layout changes; movement queued before
            // this update uses the previous topology.
            if (_latestMove is { } move) { _reliable.Enqueue(new(move, null, null)); _latestMove = null; }
            _reliable.Enqueue(new(null, update, null));
            if (_reliable.Count > 4096) { Close(); return false; }
            if (_signal.CurrentCount == 0) _signal.Release();
        }
        return true;
    }

    public bool QueueOwnership(string action)
    {
        var update = new OwnershipUpdate(OwnershipUpdate.CurrentVersion, action);
        update.Validate();
        if (IsClosed) return false;
        lock (_queueLock)
        {
            if (IsClosed) return false;
            // A release must follow every preceding move and press on the wire.
            if (_latestMove is { } move) { _reliable.Enqueue(new(move, null, null)); _latestMove = null; }
            _reliable.Enqueue(new(null, null, update));
            if (_reliable.Count > 4096) { Close(); return false; }
            if (_signal.CurrentCount == 0) _signal.Release();
        }
        return true;
    }

    private static bool Allows(DirectionCapabilities caps, InputEvent input) => input.Kind switch
    {
        InputKind.Move or InputKind.ButtonDown or InputKind.ButtonUp or InputKind.Wheel => caps.Pointer,
        InputKind.KeyDown or InputKind.KeyUp => caps.Keyboard,
        _ => false
    };

    private async Task SendLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await _signal.WaitAsync(TimeSpan.FromSeconds(2), _stop.Token);
                if (Environment.TickCount64 - Interlocked.Read(ref _lastReceive) > 10000)
                    throw new IOException("Peer heartbeat timed out");
                while (true)
                {
                    Outbound? outbound;
                    lock (_queueLock)
                    {
                        if (_reliable.Count != 0) outbound = _reliable.Dequeue();
                        else if (_latestMove is { } move)
                        {
                            outbound = new(move, null, null);
                            _latestMove = null;
                        }
                        else outbound = null;
                    }
                    if (outbound is null) break;
                    if (outbound.Value.Input is { } input)
                        await _channel.SendInputAsync(input, _stop.Token);
                    else if (outbound.Value.Layout is { } layout)
                        await _channel.SendControlAsync(new { type = "layout", layout }, _stop.Token);
                    else if (outbound.Value.Ownership is { } ownership)
                        await _channel.SendControlAsync(new { type = "ownership", ownership }, _stop.Token);
                }
                if (Environment.TickCount64 - _lastPing >= 2000)
                {
                    await _channel.SendControlAsync(new { type = "ping" }, _stop.Token);
                    _lastPing = Environment.TickCount64;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Close(); }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var frame = await _channel.ReceiveAsync(_stop.Token);
                Interlocked.Exchange(ref _lastReceive, Environment.TickCount64);
                if (frame.Type == FrameType.Input)
                {
                    var input = frame.ReadInput();
                    if (!Allows(Capabilities.RemoteToLocal, input))
                        throw new InvalidDataException("Peer sent unsupported input capability");
                    _onInput(this, input);
                }
                else if (frame.Type == FrameType.Control)
                {
                    JsonElement control = frame.ReadControl<JsonElement>();
                    if (control.ValueKind != JsonValueKind.Object ||
                        !control.TryGetProperty("type", out var type) ||
                        type.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Invalid control message");
                    switch (type.GetString())
                    {
                        case "ping":
                            break;
                        case "layout":
                            if (!control.TryGetProperty("layout", out var payload))
                                throw new InvalidDataException("Missing layout payload");
                            var update = payload.Deserialize<LayoutUpdate>()
                                ?? throw new InvalidDataException("Empty layout payload");
                            update.Validate();
                            _onLayout(this, update);
                            break;
                        case "ownership":
                            if (!control.TryGetProperty("ownership", out var ownerPayload))
                                throw new InvalidDataException("Missing ownership payload");
                            var ownerUpdate = ownerPayload.Deserialize<OwnershipUpdate>()
                                ?? throw new InvalidDataException("Empty ownership payload");
                            ownerUpdate.Validate();
                            _onOwnership(this, ownerUpdate);
                            break;
                        default:
                            throw new InvalidDataException("Unknown control message");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Close(); }
        finally
        {
            Close();
            if (_sendTask is not null) await _sendTask;
            await _channel.DisposeAsync();
            lock (_queueLock) _signal.Dispose();
            _stop.Dispose();
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _stop.Cancel();
        _client.Dispose();
        _onClosed(this);
    }

    public void Dispose() => Close();
}
