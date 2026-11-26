using System.Buffers.Binary;
using System.Text.Json;

namespace ShareCon.Core;

public static class Protocol
{
    public const int Version = 2;
    public const int MaxHandshakeBytes = 16 * 1024;
    public const int MaxFrameBytes = 1024 * 1024;
}

public enum InputKind : byte
{
    Move = 1,
    ButtonDown = 2,
    ButtonUp = 3,
    Wheel = 4,
    KeyDown = 5,
    KeyUp = 6
}

/// <summary>
/// X/Y and Move deltas use physical screen pixels. Wheel deltas use lines.
/// Code uses USB HID Usage (keyboard page 0x07, mouse buttons 1..).
/// Timestamp is Unix milliseconds, for diagnostics only.
/// </summary>
public readonly record struct InputEvent(
    InputKind Kind, double X, double Y, double DeltaX, double DeltaY,
    int Code, long Timestamp)
{
    public const int WireSize = 45;

    public byte[] Encode()
    {
        Validate();
        byte[] bytes = new byte[WireSize];
        bytes[0] = (byte)Kind;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), BitConverter.DoubleToInt64Bits(X));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(9), BitConverter.DoubleToInt64Bits(Y));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(17), BitConverter.DoubleToInt64Bits(DeltaX));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(25), BitConverter.DoubleToInt64Bits(DeltaY));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(33), Code);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(37), Timestamp);
        return bytes;
    }

    public static InputEvent Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != WireSize || !Enum.IsDefined((InputKind)bytes[0]))
            throw new InvalidDataException("Invalid input frame");
        var input = new InputEvent(
            (InputKind)bytes[0],
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes[1..])),
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes[9..])),
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes[17..])),
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes[25..])),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[33..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[37..]));
        input.Validate();
        return input;
    }

    public void Validate()
    {
        if (!Enum.IsDefined(Kind) || !double.IsFinite(X) || !double.IsFinite(Y) ||
            !double.IsFinite(DeltaX) || !double.IsFinite(DeltaY) || Timestamp < 0 ||
            Kind switch
            {
                InputKind.Move or InputKind.Wheel => Code != 0,
                InputKind.ButtonDown or InputKind.ButtonUp => Code is < 1 or > 32,
                InputKind.KeyDown or InputKind.KeyUp => Code is < 0x04 or > 0xE7,
                _ => true
            })
            throw new InvalidDataException("Invalid input event");
    }
}

public sealed record DeviceCapabilities(
    bool CanCapture, bool CanReceive, bool Pointer, bool Keyboard, bool Text, bool Touch);

public sealed record DeviceHello(
    string DeviceId, string Name, int Width, int Height, double Scale,
    DeviceCapabilities Capabilities, string PlatformId, int ListenPort = 43822)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(DeviceId) || DeviceId.Length > 128 ||
            string.IsNullOrWhiteSpace(Name) || Name.Length > 128 ||
            Width is < 1 or > 100000 || Height is < 1 or > 100000 ||
            !double.IsFinite(Scale) || Scale is < 0.1 or > 16 ||
            Capabilities is null || string.IsNullOrWhiteSpace(PlatformId) ||
            PlatformId.Length > 32 || PlatformId.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) ||
            ListenPort is < 1 or > 65535)
            throw new InvalidDataException("Invalid device hello");
    }
}

public sealed record DirectionCapabilities(bool Pointer, bool Keyboard, bool Text, bool Touch)
{
    public bool Any => Pointer || Keyboard || Text || Touch;
}

public sealed record NegotiatedCapabilities(
    DirectionCapabilities LocalToRemote, DirectionCapabilities RemoteToLocal)
{
    public static NegotiatedCapabilities Negotiate(DeviceCapabilities local, DeviceCapabilities remote)
    {
        static DirectionCapabilities Direction(DeviceCapabilities from, DeviceCapabilities to) =>
            new(from.CanCapture && to.CanReceive && from.Pointer && to.Pointer,
                from.CanCapture && to.CanReceive && from.Keyboard && to.Keyboard,
                from.CanCapture && to.CanReceive && from.Text && to.Text,
                from.CanCapture && to.CanReceive && from.Touch && to.Touch);
        return new(Direction(local, remote), Direction(remote, local));
    }
}

public enum FrameType : byte { Control = 1, Input = 2 }

public readonly record struct ReceivedFrame(FrameType Type, byte[] Payload)
{
    public InputEvent ReadInput() => Type == FrameType.Input
        ? InputEvent.Decode(Payload)
        : throw new InvalidOperationException("Not an input frame");

    public T ReadControl<T>() => Type == FrameType.Control
        ? JsonSerializer.Deserialize<T>(Payload) ?? throw new InvalidDataException("Empty control frame")
        : throw new InvalidOperationException("Not a control frame");
}
