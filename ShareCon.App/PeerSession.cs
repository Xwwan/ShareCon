using System.Collections.Generic;
using System.Net.Sockets;
using ShareCon.Core;

namespace ShareCon.App;

/// <summary>One authenticated connection. A dedicated worker sends input; the hook never performs I/O.</summary>
public sealed class PeerSession : IDisposable
{
    private readonly TcpClient _client;
    private readonly SecureChannel _channel;
    private readonly Action<PeerSession, InputEvent> _onInput;
    private readonly Action<PeerSession> _onClosed;
    private readonly object _queueLock = new();
    private readonly Queue<InputEvent> _reliable = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private InputEvent? _latestMove;
    private int _closed;
    private long _lastReceive = Environment.TickCount64;
    private long _lastPing = Environment.TickCount64;
    private Task? _sendTask;

    public PeerSession(TcpClient client, ChannelHandshake handshake,
        Action<PeerSession, InputEvent> onInput, Action<PeerSession> onClosed)
    {
        _client = client;
        _channel = handshake.Channel;
        Remote = handshake.Remote;
        Capabilities = handshake.Capabilities;
        _onInput = onInput;
        _onClosed = onClosed;
        _client.NoDelay = true;
    }

    public DeviceHello Remote { get; }
    public NegotiatedCapabilities Capabilities { get; }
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
            if (input.Kind == InputKind.Move) _latestMove = input;
            else
            {
                if (_latestMove is { } move) { _reliable.Enqueue(move); _latestMove = null; }
                _reliable.Enqueue(input);
            }
            // Never drop a key-up or mouse-up. Close instead; the receiver releases all presses.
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
                    InputEvent? input;
                    lock (_queueLock)
                    {
                        if (_reliable.Count != 0) input = _reliable.Dequeue();
                        else { input = _latestMove; _latestMove = null; }
                    }
                    if (input is null) break;
                    await _channel.SendInputAsync(input.Value, _stop.Token);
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
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Close(); }
        finally
        {
            Close();
            if (_sendTask is not null) await _sendTask;
            await _channel.DisposeAsync();
            _signal.Dispose();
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
