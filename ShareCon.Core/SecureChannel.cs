using System.Buffers.Binary;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShareCon.Core;

public static partial class PairingCode
{
    public static string Generate() => Encode(RandomNumberGenerator.GetBytes(16));

    public static string Encode(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != 16) throw new ArgumentException("Pairing secret must be 128 bits");
        return Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static byte[] Decode(string code)
    {
        if (code is null || !CodePattern().IsMatch(code))
            throw new FormatException("Pairing code must be 22 base64url characters");
        byte[] value = Convert.FromBase64String(code.Replace('-', '+').Replace('_', '/') + "==");
        if (value.Length != 16 || Encode(value) != code)
            throw new FormatException("Invalid pairing code");
        return value;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{22}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}

public sealed record ChannelHandshake(
    SecureChannel Channel, DeviceHello Remote,
    NegotiatedCapabilities Capabilities, byte[] SharedSecret);

/// <summary>
/// Version 1 authenticated TCP stream. ECDH P-256 gives a fresh key per connection;
/// HMAC authenticates both sides with a 128-bit pairing code or a stored peer secret.
/// Frames use directional AES-256-GCM keys and exact sequence counters.
/// </summary>
public sealed class SecureChannel : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly AesGcm _sendCipher;
    private readonly AesGcm _receiveCipher;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ulong _sendCounter;
    private ulong _receiveCounter;
    private bool _sendFaulted;
    private bool _disposed;

    private SecureChannel(Stream stream, byte[] sendKey, byte[] receiveKey)
    {
        _stream = stream;
        _sendCipher = new AesGcm(sendKey, 16);
        _receiveCipher = new AesGcm(receiveKey, 16);
    }

    public static Task<ChannelHandshake> PairAsClientAsync(Stream stream, DeviceHello local,
        string pairingCode, CancellationToken cancellationToken = default) =>
        HandshakeAsClientAsync(stream, local, PairingCode.Decode(pairingCode), true, null, cancellationToken);

    public static Task<ChannelHandshake> PairAsServerAsync(Stream stream, DeviceHello local,
        string pairingCode, CancellationToken cancellationToken = default)
    {
        byte[] secret = PairingCode.Decode(pairingCode);
        return HandshakeAsServerAsync(stream, local, _ => secret, true, cancellationToken);
    }

    public static Task<ChannelHandshake> ConnectAsClientAsync(Stream stream, DeviceHello local,
        byte[] sharedSecret, string? expectedPeerId = null, CancellationToken cancellationToken = default) =>
        HandshakeAsClientAsync(stream, local, sharedSecret, false, expectedPeerId, cancellationToken);

    public static Task<ChannelHandshake> ConnectAsServerAsync(Stream stream, DeviceHello local,
        byte[] sharedSecret, CancellationToken cancellationToken = default) =>
        HandshakeAsServerAsync(stream, local, _ => sharedSecret, false, cancellationToken);

    /// <summary>Look up an established secret by claimed device ID; the claim is authenticated before return.</summary>
    public static Task<ChannelHandshake> ConnectAsServerAsync(Stream stream, DeviceHello local,
        Func<DeviceHello, byte[]?> secretLookup, CancellationToken cancellationToken = default) =>
        HandshakeAsServerAsync(stream, local, secretLookup, false, cancellationToken);

    private sealed record Offer(int Version, string Mode, DeviceHello Hello, string Nonce, string PublicKey);
    private sealed record ChallengePayload(int Version, string Mode, DeviceHello Hello, string Nonce, string PublicKey);
    private sealed record Challenge(ChallengePayload Payload, string Proof);
    private sealed record ClientProof(string Proof);
    private sealed record ServerAck(string Proof);

    private static async Task<ChannelHandshake> HandshakeAsClientAsync(Stream stream, DeviceHello local,
        byte[] secret, bool pairing, string? expectedPeerId, CancellationToken ct)
    {
        ValidateHandshakeArguments(stream, local, secret);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        string mode = pairing ? "pair" : "connect";
        var offer = new Offer(Protocol.Version, mode, local,
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            Convert.ToBase64String(ecdh.ExportSubjectPublicKeyInfo()));
        byte[] offerBytes = JsonSerializer.SerializeToUtf8Bytes(offer);
        await WritePlainAsync(stream, offerBytes, ct).ConfigureAwait(false);

        var challenge = JsonSerializer.Deserialize<Challenge>(await ReadPlainAsync(stream, ct).ConfigureAwait(false))
            ?? throw new InvalidDataException("Missing challenge");
        if (challenge.Payload is null || challenge.Payload.Version != Protocol.Version ||
            challenge.Payload.Mode != mode || challenge.Payload.Hello is null ||
            challenge.Payload.Nonce is null || challenge.Payload.PublicKey is null ||
            challenge.Proof is null)
            throw new InvalidDataException("Invalid challenge");
        challenge.Payload.Hello.Validate();
        if (expectedPeerId is not null && challenge.Payload.Hello.DeviceId != expectedPeerId)
            throw new AuthenticationException("Peer identity mismatch");
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(challenge.Payload);
        VerifyProof(secret, "server", offerBytes, payloadBytes, challenge.Proof);
        string proof = ComputeProof(secret, "client", offerBytes, payloadBytes);
        await WritePlainAsync(stream, JsonSerializer.SerializeToUtf8Bytes(new ClientProof(proof)), ct)
            .ConfigureAwait(false);
        var ack = JsonSerializer.Deserialize<ServerAck>(await ReadPlainAsync(stream, ct).ConfigureAwait(false))
            ?? throw new InvalidDataException("Missing server acknowledgement");
        VerifyProof(secret, "ack", offerBytes, payloadBytes, ack.Proof);
        byte[] keyMaterial = DeriveEcdh(ecdh, challenge.Payload.PublicKey);
        return CompleteHandshake(stream, local, challenge.Payload.Hello, secret,
            keyMaterial, offerBytes, payloadBytes, pairing, isClient: true);
    }

    private static async Task<ChannelHandshake> HandshakeAsServerAsync(Stream stream, DeviceHello local,
        Func<DeviceHello, byte[]?> secretLookup, bool pairing, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(secretLookup);
        local.Validate();
        byte[] offerBytes = await ReadPlainAsync(stream, ct).ConfigureAwait(false);
        var offer = JsonSerializer.Deserialize<Offer>(offerBytes)
            ?? throw new InvalidDataException("Missing offer");
        string mode = pairing ? "pair" : "connect";
        if (offer.Version != Protocol.Version || offer.Mode != mode || offer.Hello is null ||
            offer.Nonce is null || offer.PublicKey is null)
            throw new InvalidDataException("Unsupported protocol or invalid offer");
        offer.Hello.Validate();
        byte[] secret = secretLookup(offer.Hello)
            ?? throw new AuthenticationException("Unknown peer");
        ValidateSecret(secret);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var payload = new ChallengePayload(Protocol.Version, mode, local,
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            Convert.ToBase64String(ecdh.ExportSubjectPublicKeyInfo()));
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        string serverProof = ComputeProof(secret, "server", offerBytes, payloadBytes);
        await WritePlainAsync(stream, JsonSerializer.SerializeToUtf8Bytes(new Challenge(payload, serverProof)), ct)
            .ConfigureAwait(false);
        var response = JsonSerializer.Deserialize<ClientProof>(await ReadPlainAsync(stream, ct).ConfigureAwait(false))
            ?? throw new InvalidDataException("Missing client proof");
        VerifyProof(secret, "client", offerBytes, payloadBytes, response.Proof);
        await WritePlainAsync(stream, JsonSerializer.SerializeToUtf8Bytes(
            new ServerAck(ComputeProof(secret, "ack", offerBytes, payloadBytes))), ct)
            .ConfigureAwait(false);
        byte[] keyMaterial = DeriveEcdh(ecdh, offer.PublicKey);
        return CompleteHandshake(stream, local, offer.Hello, secret,
            keyMaterial, offerBytes, payloadBytes, pairing, isClient: false);
    }

    private static ChannelHandshake CompleteHandshake(Stream stream, DeviceHello local, DeviceHello remote,
        byte[] secret, byte[] ecdhMaterial, byte[] offerBytes, byte[] payloadBytes,
        bool pairing, bool isClient)
    {
        byte[] transcript = SHA256.HashData(Concat(offerBytes, payloadBytes));
        byte[] clientToServer = Kdf(ecdhMaterial, secret, "ShareCon v1 client->server", transcript);
        byte[] serverToClient = Kdf(ecdhMaterial, secret, "ShareCon v1 server->client", transcript);
        byte[] pairedSecret = pairing
            ? Kdf(ecdhMaterial, secret, "ShareCon v1 paired secret", transcript)
            : (byte[])secret.Clone();
        CryptographicOperations.ZeroMemory(ecdhMaterial);
        var channel = new SecureChannel(stream,
            isClient ? clientToServer : serverToClient,
            isClient ? serverToClient : clientToServer);
        CryptographicOperations.ZeroMemory(clientToServer);
        CryptographicOperations.ZeroMemory(serverToClient);
        return new(channel, remote,
            NegotiatedCapabilities.Negotiate(local.Capabilities, remote.Capabilities), pairedSecret);
    }

    private static byte[] DeriveEcdh(ECDiffieHellman own, string publicKey)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(publicKey); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid peer public key", ex); }
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(bytes, out int read);
        if (read != bytes.Length) throw new InvalidDataException("Trailing peer public key data");
        return own.DeriveKeyMaterial(peer.PublicKey);
    }

    private static byte[] Kdf(byte[] ikm, byte[] salt, string label, byte[] transcript) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt,
            Concat(Encoding.UTF8.GetBytes(label), transcript));

    private static string ComputeProof(byte[] secret, string role, byte[] offer, byte[] payload)
    {
        byte[] message = Concat(Encoding.UTF8.GetBytes("ShareCon v1 " + role), offer, payload);
        return Convert.ToBase64String(HMACSHA256.HashData(secret, message));
    }

    private static void VerifyProof(byte[] secret, string role, byte[] offer, byte[] payload, string encoded)
    {
        byte[] expected = Convert.FromBase64String(ComputeProof(secret, role, offer, payload));
        byte[] supplied;
        try { supplied = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new AuthenticationException("Invalid authentication proof"); }
        if (!CryptographicOperations.FixedTimeEquals(expected, supplied))
            throw new AuthenticationException("Authentication failed");
    }

    private static void ValidateHandshakeArguments(Stream stream, DeviceHello hello, byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(secret);
        hello.Validate();
        ValidateSecret(secret);
    }

    private static void ValidateSecret(byte[] secret)
    {
        if (secret.Length is < 16 or > 64) throw new ArgumentException("Secret must be at least 128 bits");
    }

    private static byte[] Concat(params byte[][] chunks)
    {
        int length = chunks.Sum(chunk => chunk.Length);
        byte[] result = new byte[length];
        int offset = 0;
        foreach (byte[] chunk in chunks)
        {
            chunk.CopyTo(result, offset);
            offset += chunk.Length;
        }
        return result;
    }

    private static async Task WritePlainAsync(Stream stream, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length > Protocol.MaxHandshakeBytes) throw new InvalidDataException("Handshake too large");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadPlainAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 2 || size > Protocol.MaxHandshakeBytes)
            throw new InvalidDataException("Invalid handshake size");
        byte[] bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    }

    public Task SendInputAsync(InputEvent input, CancellationToken cancellationToken = default) =>
        SendAsync(FrameType.Input, input.Encode(), cancellationToken);

    public Task SendControlAsync<T>(T control, CancellationToken cancellationToken = default) =>
        SendAsync(FrameType.Control, JsonSerializer.SerializeToUtf8Bytes(control), cancellationToken);

    private async Task SendAsync(FrameType type, byte[] payload, CancellationToken ct)
    {
        if (payload.Length + 1 > Protocol.MaxFrameBytes)
            throw new InvalidDataException("Frame too large");
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sendFaulted) throw new IOException("Encrypted stream is no longer writable");
            if (_sendCounter == ulong.MaxValue) throw new InvalidOperationException("Sequence exhausted");
            ulong counter = _sendCounter++;
            byte[] plain = new byte[payload.Length + 1];
            plain[0] = (byte)type;
            payload.CopyTo(plain, 1);
            byte[] encrypted = new byte[8 + plain.Length + 16];
            BinaryPrimitives.WriteUInt64LittleEndian(encrypted, counter);
            byte[] nonce = new byte[12];
            BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), counter);
            _sendCipher.Encrypt(nonce, plain, encrypted.AsSpan(8, plain.Length),
                encrypted.AsSpan(8 + plain.Length, 16), encrypted.AsSpan(0, 8));
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, encrypted.Length);
            try
            {
                await _stream.WriteAsync(header, ct).ConfigureAwait(false);
                await _stream.WriteAsync(encrypted, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch { _sendFaulted = true; throw; }
        }
        finally { _sendLock.Release(); }
    }

    public async Task<ReceivedFrame> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] header = new byte[4];
        await _stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 25 || size > Protocol.MaxFrameBytes + 24)
            throw new InvalidDataException("Invalid encrypted frame size");
        byte[] encrypted = new byte[size];
        await _stream.ReadExactlyAsync(encrypted, cancellationToken).ConfigureAwait(false);
        ulong counter = BinaryPrimitives.ReadUInt64LittleEndian(encrypted);
        if (counter != _receiveCounter) throw new AuthenticationException("Replay or sequence gap");
        byte[] nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), counter);
        int plainSize = size - 24;
        byte[] plain = new byte[plainSize];
        _receiveCipher.Decrypt(nonce, encrypted.AsSpan(8, plainSize),
            encrypted.AsSpan(8 + plainSize, 16), plain, encrypted.AsSpan(0, 8));
        if (plain.Length < 1 || !Enum.IsDefined((FrameType)plain[0]))
            throw new InvalidDataException("Unknown frame type");
        if (_receiveCounter == ulong.MaxValue) throw new InvalidOperationException("Sequence exhausted");
        _receiveCounter++;
        return new((FrameType)plain[0], plain[1..]);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _sendCipher.Dispose();
        _receiveCipher.Dispose();
        _sendLock.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}
