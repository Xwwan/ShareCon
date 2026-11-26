using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ShareCon.Core;

/// <summary>
/// A LAN announcement is only a hint for the UI. Its identity and capabilities are
/// untrusted until the normal authenticated TCP handshake completes.
/// </summary>
public sealed record DiscoveredDevice(
    string DeviceId, string Name, string PlatformId, string Address, int Port,
    DateTimeOffset LastSeenUtc, DeviceCapabilities Capabilities,
    int Width, int Height, double Scale);

public sealed class LanDiscovery : IAsyncDisposable
{
    public const int DefaultPort = 43823;
    public const int DiscoveryVersion = 1;
    private const int MaxDatagramBytes = 1200;
    private const int MaxDevices = 128;
    private static readonly TimeSpan InterfaceRefreshInterval = TimeSpan.FromSeconds(10);
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.43.23");

    private readonly object _gate = new();
    private readonly DeviceHello _local;
    private readonly int _port;
    private readonly TimeSpan _announceInterval;
    private readonly TimeSpan _staleAfter;
    private readonly byte[] _announcement;
    private readonly Dictionary<string, DiscoveredDevice> _devices = new(StringComparer.Ordinal);
    private readonly HashSet<IPAddress> _joinedInterfaces = new();
    private int _interfacesChanged = 1;
    private bool _networkChangeSubscribed;
    private UdpClient? _socket;
    private CancellationTokenSource? _stop;
    private Task? _receiveTask;
    private Task? _announceTask;
    private bool _disposed;

    private sealed record Announcement(int Version, DeviceHello Hello);
    private readonly record struct Ipv4Interface(IPAddress Address, IPAddress Mask);

    public LanDiscovery(DeviceHello local, int discoveryPort = DefaultPort,
        TimeSpan? announceInterval = null, TimeSpan? staleAfter = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        local.Validate();
        if (discoveryPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(discoveryPort));
        _announceInterval = announceInterval ?? TimeSpan.FromSeconds(2);
        _staleAfter = staleAfter ?? TimeSpan.FromSeconds(8);
        if (_announceInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(announceInterval));
        if (_staleAfter <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(staleAfter));
        _local = local;
        _port = discoveryPort;
        _announcement = JsonSerializer.SerializeToUtf8Bytes(new Announcement(DiscoveryVersion, local));
        if (_announcement.Length > MaxDatagramBytes)
            throw new ArgumentException("Device announcement is too large", nameof(local));
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_socket is not null) return;
            var socket = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                if (OperatingSystem.IsWindows()) socket.Client.ExclusiveAddressUse = false;
                socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
                socket.EnableBroadcast = true;
                socket.MulticastLoopback = true;
                socket.Client.SetSocketOption(SocketOptionLevel.IP,
                    SocketOptionName.MulticastTimeToLive, 1);
                try { socket.JoinMulticastGroup(MulticastGroup); }
                catch (Exception error) when (error is SocketException or ArgumentException or
                    PlatformNotSupportedException) { /* Broadcast still works without multicast membership. */ }
                try
                {
                    NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                    _networkChangeSubscribed = true;
                }
                catch (Exception error) when (error is NetworkInformationException or
                    PlatformNotSupportedException or SocketException)
                {
                    /* The periodic refresh remains available when change notifications are not. */
                }
                _socket = socket;
                _stop = new CancellationTokenSource();
                _receiveTask = ReceiveLoopAsync(socket, _stop.Token);
                _announceTask = AnnounceLoopAsync(socket, _stop.Token);
            }
            catch
            {
                if (_networkChangeSubscribed)
                {
                    NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                    _networkChangeSubscribed = false;
                }
                _socket = null;
                _stop?.Dispose();
                _stop = null;
                socket.Dispose();
                throw;
            }
        }
    }

    public IReadOnlyList<DiscoveredDevice> Snapshot()
    {
        lock (_gate)
        {
            Prune(DateTimeOffset.UtcNow);
            return _devices.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.DeviceId, StringComparer.Ordinal).ToArray();
        }
    }

    private async Task ReceiveLoopAsync(UdpClient socket, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await socket.ReceiveAsync(stop); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (stop.IsCancellationRequested) break;
                try { await Task.Delay(250, stop); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            if (received.Buffer.Length is 0 or > MaxDatagramBytes ||
                !TryParse(received.Buffer, received.RemoteEndPoint.Address, out var device))
                continue;
            lock (_gate)
            {
                if (_disposed) break;
                var now = DateTimeOffset.UtcNow;
                Prune(now);
                if (_devices.Count >= MaxDevices && !_devices.ContainsKey(device.DeviceId))
                {
                    var oldest = _devices.Values.MinBy(d => d.LastSeenUtc)!;
                    _devices.Remove(oldest.DeviceId);
                }
                _devices[device.DeviceId] = device with { LastSeenUtc = now };
            }
        }
    }

    private bool TryParse(byte[] datagram, IPAddress source, out DiscoveredDevice device)
    {
        device = null!;
        try
        {
            var announcement = JsonSerializer.Deserialize<Announcement>(datagram);
            if (announcement?.Version != DiscoveryVersion || announcement.Hello is null)
                return false;
            var hello = announcement.Hello;
            hello.Validate();
            if (hello.DeviceId == _local.DeviceId ||
                hello.DeviceId.Any(char.IsControl) || hello.Name.Any(char.IsControl))
                return false;
            device = new DiscoveredDevice(hello.DeviceId, hello.Name, hello.PlatformId,
                source.ToString(), hello.ListenPort, DateTimeOffset.UtcNow,
                hello.Capabilities, hello.Width, hello.Height, hello.Scale);
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private async Task AnnounceLoopAsync(UdpClient socket, CancellationToken stop)
    {
        IPEndPoint[] destinations =
        [
            new(MulticastGroup, _port),
            new(IPAddress.Broadcast, _port)
        ];
        var refreshAt = DateTimeOffset.MinValue;
        while (!stop.IsCancellationRequested)
        {
            var changed = Interlocked.Exchange(ref _interfacesChanged, 0) != 0;
            var now = DateTimeOffset.UtcNow;
            if (changed || now >= refreshAt)
            {
                var interfaces = GetActiveIpv4Interfaces();
                if (changed) _joinedInterfaces.Clear();
                else _joinedInterfaces.IntersectWith(interfaces.Select(i => i.Address));
                var addresses = new HashSet<IPAddress> { MulticastGroup, IPAddress.Broadcast };
                foreach (var network in interfaces)
                {
                    if (_joinedInterfaces.Add(network.Address))
                    {
                        try { socket.JoinMulticastGroup(MulticastGroup, network.Address); }
                        catch (Exception error) when (error is SocketException or ArgumentException or
                            PlatformNotSupportedException or InvalidOperationException)
                        { _joinedInterfaces.Remove(network.Address); }
                        catch (ObjectDisposedException) { return; }
                    }
                    var broadcast = BroadcastAddress(network.Address, network.Mask);
                    if (!broadcast.Equals(network.Address)) addresses.Add(broadcast);
                }
                destinations = addresses.Select(address => new IPEndPoint(address, _port)).ToArray();
                refreshAt = now + InterfaceRefreshInterval;
            }
            foreach (var destination in destinations)
            {
                try { await socket.SendAsync(_announcement, destination, stop); }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { /* Network may be temporarily unavailable. */ }
            }
            try { await Task.Delay(_announceInterval, stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        Interlocked.Exchange(ref _interfacesChanged, 1);

    private static IReadOnlyList<Ipv4Interface> GetActiveIpv4Interfaces()
    {
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (Exception error) when (error is NetworkInformationException or
            PlatformNotSupportedException or SocketException)
        {
            return [];
        }
        var addresses = new List<Ipv4Interface>();
        foreach (var adapter in all)
        {
            try
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                IPInterfaceProperties properties = adapter.GetIPProperties();
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                        unicast.IPv4Mask is { AddressFamily: AddressFamily.InterNetwork } mask)
                        addresses.Add(new Ipv4Interface(unicast.Address, mask));
                }
            }
            catch (Exception error) when (error is NetworkInformationException or SocketException or
                ObjectDisposedException or PlatformNotSupportedException) { }
        }
        return addresses;
    }

    private static IPAddress BroadcastAddress(IPAddress address, IPAddress mask)
    {
        var addressBytes = address.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        for (int i = 0; i < 4; i++)
            addressBytes[i] |= (byte)~maskBytes[i];
        return new IPAddress(addressBytes);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var stale in _devices.Values.Where(d => now - d.LastSeenUtc > _staleAfter)
            .Select(d => d.DeviceId).ToArray())
            _devices.Remove(stale);
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? stop;
        UdpClient? socket;
        Task? receive;
        Task? announce;
        bool subscribed;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            stop = _stop;
            socket = _socket;
            receive = _receiveTask;
            announce = _announceTask;
            subscribed = _networkChangeSubscribed;
            _networkChangeSubscribed = false;
            _socket = null;
        }
        if (subscribed) NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        stop?.Cancel();
        socket?.Dispose();
        if (receive is not null && announce is not null)
            await Task.WhenAll(receive, announce);
        stop?.Dispose();
    }
}
