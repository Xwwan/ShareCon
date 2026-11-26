using System.Globalization;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace ShareCon.Core;

/// <summary>
/// SRP-6a from RFC 5054, sections 2.4/2.6 and Appendix A (2048-bit group).
/// SHA-256 replaces the RFC's SHA-1 in k, x and u. The group is fixed rather
/// than supplied by a peer, and each pairing attempt gets a new salt.
/// </summary>
internal static class Srp6a
{
    internal const int PublicBytes = 256;
    internal const int SaltBytes = 16;
    private static readonly BigInteger Modulus = BigInteger.Parse(
        "0" +
        "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC319294" +
        "3DB56050A37329CBB4A099ED8193E0757767A13DD52312AB4B03310D" +
        "CD7F48A9DA04FD50E8083969EDB767B0CF6095179A163AB3661A05FB" +
        "D5FAAAE82918A9962F0B93B855F97993EC975EEAA80D740ADBF4FF74" +
        "7359D041D5C33EA71D281E446B14773BCA97B43A23FB801676BD207A" +
        "436C6481F1D2B9078717461A5B9D32E688F87748544523B524B0D57D" +
        "5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6AF874E73" +
        "03CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB6" +
        "94B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F" +
        "9E4AFF73", NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    private static readonly BigInteger Generator = new(2);
    private static readonly BigInteger Multiplier = HashInteger(Concat(
        Pad(Modulus), Pad(Generator)));

    internal static BigInteger NewPrivate()
    {
        BigInteger value;
        do { value = new BigInteger(RandomNumberGenerator.GetBytes(32), isUnsigned: true, isBigEndian: true); }
        while (value.IsZero);
        return value;
    }

    internal static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltBytes);

    internal static BigInteger ClientPublic(BigInteger a) => BigInteger.ModPow(Generator, a, Modulus);

    internal static BigInteger Verifier(string code, byte[] salt) =>
        BigInteger.ModPow(Generator, PasswordExponent(code, salt), Modulus);

    internal static BigInteger ServerPublic(BigInteger b, BigInteger verifier) =>
        (Multiplier * verifier + BigInteger.ModPow(Generator, b, Modulus)) % Modulus;

    internal static byte[] ClientSecret(string code, byte[] salt, BigInteger a,
        BigInteger clientPublic, BigInteger serverPublic)
    {
        ValidateSalt(salt);
        ValidatePublic(serverPublic);
        BigInteger x = PasswordExponent(code, salt);
        BigInteger u = Scrambling(clientPublic, serverPublic);
        BigInteger baseValue = (serverPublic - Multiplier * BigInteger.ModPow(Generator, x, Modulus)) % Modulus;
        if (baseValue.Sign < 0) baseValue += Modulus;
        if (baseValue.IsZero) throw new AuthenticationException("Invalid SRP server public value");
        return Pad(BigInteger.ModPow(baseValue, a + u * x, Modulus));
    }

    internal static byte[] ServerSecret(BigInteger b, BigInteger verifier,
        BigInteger clientPublic, BigInteger serverPublic)
    {
        ValidatePublic(clientPublic);
        BigInteger u = Scrambling(clientPublic, serverPublic);
        BigInteger baseValue = clientPublic * BigInteger.ModPow(verifier, u, Modulus) % Modulus;
        if (baseValue.IsZero) throw new AuthenticationException("Invalid SRP client public value");
        return Pad(BigInteger.ModPow(baseValue, b, Modulus));
    }

    internal static string EncodePublic(BigInteger value) => Convert.ToBase64String(Pad(value));

    internal static BigInteger DecodePublic(string? encoded)
    {
        if (encoded is null) throw new InvalidDataException("Missing SRP public value");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid SRP public value", ex); }
        if (bytes.Length != PublicBytes || Convert.ToBase64String(bytes) != encoded)
            throw new InvalidDataException("Invalid SRP public value length or encoding");
        BigInteger value = new(bytes, isUnsigned: true, isBigEndian: true);
        ValidatePublic(value);
        return value;
    }

    internal static byte[] DecodeSalt(string? encoded)
    {
        if (encoded is null) throw new InvalidDataException("Missing SRP salt");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid SRP salt", ex); }
        ValidateSalt(bytes);
        if (Convert.ToBase64String(bytes) != encoded)
            throw new InvalidDataException("Invalid SRP salt encoding");
        return bytes;
    }

    private static BigInteger PasswordExponent(string code, byte[] salt)
    {
        byte[] identityPassword = Encoding.ASCII.GetBytes("ShareCon:" + code);
        byte[] inner = SHA256.HashData(identityPassword);
        byte[] salted = Concat(salt, inner);
        byte[] outer = SHA256.HashData(salted);
        BigInteger exponent = new(outer, isUnsigned: true, isBigEndian: true);
        CryptographicOperations.ZeroMemory(identityPassword);
        CryptographicOperations.ZeroMemory(inner);
        CryptographicOperations.ZeroMemory(salted);
        CryptographicOperations.ZeroMemory(outer);
        return exponent;
    }

    private static BigInteger Scrambling(BigInteger clientPublic, BigInteger serverPublic)
    {
        BigInteger value = HashInteger(Concat(Pad(clientPublic), Pad(serverPublic)));
        if (value.IsZero) throw new AuthenticationException("Invalid SRP scrambling parameter");
        return value;
    }

    private static BigInteger HashInteger(byte[] source) =>
        new(SHA256.HashData(source), isUnsigned: true, isBigEndian: true);

    private static byte[] Pad(BigInteger value)
    {
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length > PublicBytes) throw new InvalidDataException("SRP value exceeds group size");
        byte[] padded = new byte[PublicBytes];
        bytes.CopyTo(padded, PublicBytes - bytes.Length);
        return padded;
    }

    private static void ValidatePublic(BigInteger value)
    {
        if (value <= BigInteger.One || value >= Modulus)
            throw new AuthenticationException("Invalid SRP public value");
    }

    private static void ValidateSalt(byte[] salt)
    {
        if (salt.Length != SaltBytes) throw new InvalidDataException("Invalid SRP salt length");
    }

    private static byte[] Concat(byte[] left, byte[] right)
    {
        byte[] result = new byte[left.Length + right.Length];
        left.CopyTo(result, 0);
        right.CopyTo(result, left.Length);
        return result;
    }
}
