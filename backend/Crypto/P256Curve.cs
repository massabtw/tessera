using System.Numerics;

namespace Tessera.Api.Crypto;

/// <summary>
/// Pure modular elliptic curve arithmetic over NIST P-256 (secp256r1) using FIPS 186-4 constants.
/// </summary>
public static class P256Curve
{
    public static readonly BigInteger P = FromHex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    public static readonly BigInteger A = P - 3;
    public static readonly BigInteger B = FromHex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
    public static readonly BigInteger Gx = FromHex("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296");
    public static readonly BigInteger Gy = FromHex("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5");
    public static readonly BigInteger N = FromHex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");

    public static (BigInteger X, BigInteger Y, bool IsInfinity) GetGenerator() => (Gx, Gy, false);

    public static bool IsOnCurve(BigInteger x, BigInteger y)
    {
        if (x.Sign < 0 || x >= P || y.Sign < 0 || y >= P)
        {
            return false;
        }

        BigInteger lhs = (y * y) % P;
        BigInteger x2 = (x * x) % P;
        BigInteger x3 = (x2 * x) % P;
        BigInteger rhs = ModP(x3 + (A * x) + B);
        return lhs == rhs;
    }

    public static (BigInteger X, BigInteger Y, bool IsInfinity) Add(
        (BigInteger X, BigInteger Y, bool IsInfinity) p1,
        (BigInteger X, BigInteger Y, bool IsInfinity) p2)
    {
        if (p1.IsInfinity)
        {
            return p2;
        }

        if (p2.IsInfinity)
        {
            return p1;
        }

        BigInteger x1 = ModP(p1.X);
        BigInteger y1 = ModP(p1.Y);
        BigInteger x2 = ModP(p2.X);
        BigInteger y2 = ModP(p2.Y);

        BigInteger lambda;
        if (x1 == x2)
        {
            if (y1 != y2 || y1.IsZero)
            {
                return (BigInteger.Zero, BigInteger.Zero, true);
            }

            BigInteger twoY = ModP(y1 << 1);
            if (twoY.IsZero)
            {
                return (BigInteger.Zero, BigInteger.Zero, true);
            }

            BigInteger numerator = ModP(3 * ModP(x1 * x1) + A);
            lambda = ModP(numerator * ModInverseP(twoY));
        }
        else
        {
            BigInteger dx = ModP(x2 - x1);
            BigInteger dy = ModP(y2 - y1);
            lambda = ModP(dy * ModInverseP(dx));
        }

        BigInteger x3 = ModP(lambda * lambda - x1 - x2);
        BigInteger y3 = ModP(lambda * (x1 - x3) - y1);
        return (x3, y3, false);
    }

    public static (BigInteger X, BigInteger Y, bool IsInfinity) Multiply(
        (BigInteger X, BigInteger Y, bool IsInfinity) point,
        BigInteger k)
    {
        if (point.IsInfinity)
        {
            return (BigInteger.Zero, BigInteger.Zero, true);
        }

        BigInteger scalar = ModN(k);
        if (scalar.IsZero)
        {
            return (BigInteger.Zero, BigInteger.Zero, true);
        }

        var result = (X: BigInteger.Zero, Y: BigInteger.Zero, IsInfinity: true);
        var addend = (X: ModP(point.X), Y: ModP(point.Y), IsInfinity: false);

        while (scalar.Sign > 0)
        {
            if (!scalar.IsEven)
            {
                result = Add(result, addend);
            }

            scalar >>= 1;
            if (scalar.Sign > 0)
            {
                addend = Add(addend, addend);
            }
        }

        return result;
    }

    public static string ToHex64(BigInteger value)
    {
        if (value.Sign < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Value must be non-negative.");
        }

        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Value exceeds 32 bytes.");
        }

        Span<byte> padded = stackalloc byte[32];
        padded.Clear();
        bytes.CopyTo(padded.Slice(32 - bytes.Length));
        return Convert.ToHexString((ReadOnlySpan<byte>)padded).ToLowerInvariant();
    }

    public static BigInteger FromHex(string hex)
    {
        if (!TryFromHex(hex, out BigInteger value))
        {
            throw new FormatException("Invalid hexadecimal BigInteger string.");
        }

        return value;
    }

    public static bool TryFromHex(string? hex, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        string trimmed = hex.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(2);
        }

        if (trimmed.Length == 0 || trimmed.Length > 128)
        {
            return false;
        }

        if ((trimmed.Length & 1) == 1)
        {
            trimmed = "0" + trimmed;
        }

        try
        {
            byte[] bytes = Convert.FromHexString(trimmed);
            value = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static BigInteger ModP(BigInteger v)
    {
        BigInteger r = v % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger ModN(BigInteger v)
    {
        BigInteger r = v % N;
        return r.Sign < 0 ? r + N : r;
    }

    private static BigInteger ModInverseP(BigInteger v)
    {
        BigInteger m = ModP(v);
        if (m.IsZero)
        {
            throw new DivideByZeroException("Modular inverse does not exist for zero.");
        }

        return BigInteger.ModPow(m, P - 2, P);
    }
}
