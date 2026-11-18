using System.Numerics;
using System.Security.Cryptography;
using System.Text;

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
    private static readonly BigInteger SqrtExpP = (P + BigInteger.One) >> 2;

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

        // Constant-256-iteration Montgomery ladder in Jacobian coordinates (one ModInverseP at the end).
        var r0 = (X: BigInteger.Zero, Y: BigInteger.One, Z: BigInteger.Zero);
        var r1 = (X: ModP(point.X), Y: ModP(point.Y), Z: BigInteger.One);

        for (int bit = 255; bit >= 0; bit--)
        {
            bool bitSet = !((scalar >> bit) & BigInteger.One).IsZero;
            if (bitSet)
            {
                r0 = JacobianAdd(r0, r1);
                r1 = JacobianDouble(r1);
            }
            else
            {
                r1 = JacobianAdd(r0, r1);
                r0 = JacobianDouble(r0);
            }
        }

        return JacobianToAffine(r0);
    }

    public static (BigInteger X, BigInteger Y, bool IsInfinity) HashToP256(
        string domainTag,
        long epochBucket,
        string hexId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainTag);
        ArgumentException.ThrowIfNullOrWhiteSpace(hexId);

        for (uint counter = 0; counter < 4096; counter++)
        {
            string input = FormattableString.Invariant($"{domainTag}|{epochBucket}|{hexId}|{counter}");
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
            var x = new BigInteger(digest, isUnsigned: true, isBigEndian: true);
            if (x >= P)
            {
                continue;
            }

            BigInteger x2 = (x * x) % P;
            BigInteger x3 = (x2 * x) % P;
            BigInteger rhs = ModP(x3 + (A * x) + B);
            BigInteger y = BigInteger.ModPow(rhs, SqrtExpP, P);
            if (((y * y) % P) != rhs)
            {
                continue;
            }

            if (!y.IsEven)
            {
                y = P - y;
            }

            if (IsOnCurve(x, y))
            {
                return (x, y, false);
            }
        }

        throw new InvalidOperationException("Failed to hash input onto NIST P-256 curve.");
    }

    private static (BigInteger X, BigInteger Y, BigInteger Z) JacobianDouble(
        (BigInteger X, BigInteger Y, BigInteger Z) p)
    {
        if (p.Z.IsZero || p.Y.IsZero)
        {
            return (BigInteger.Zero, BigInteger.One, BigInteger.Zero);
        }

        BigInteger z2 = (p.Z * p.Z) % P;
        BigInteger m = ModP(3 * ModP(p.X - z2) * ModP(p.X + z2));
        BigInteger y2 = (p.Y * p.Y) % P;
        BigInteger s = (4 * p.X * y2) % P;
        BigInteger y4 = (y2 * y2) % P;

        BigInteger x3 = ModP((m * m) - (2 * s));
        BigInteger y3 = ModP(m * (s - x3) - (8 * y4));
        BigInteger z3 = (2 * p.Y * p.Z) % P;
        return (x3, y3, z3);
    }

    private static (BigInteger X, BigInteger Y, BigInteger Z) JacobianAdd(
        (BigInteger X, BigInteger Y, BigInteger Z) p1,
        (BigInteger X, BigInteger Y, BigInteger Z) p2)
    {
        if (p1.Z.IsZero)
        {
            return p2;
        }

        if (p2.Z.IsZero)
        {
            return p1;
        }

        BigInteger z1Sq = (p1.Z * p1.Z) % P;
        BigInteger z2Sq = (p2.Z * p2.Z) % P;
        BigInteger u1 = (p1.X * z2Sq) % P;
        BigInteger u2 = (p2.X * z1Sq) % P;
        BigInteger z1Cu = (z1Sq * p1.Z) % P;
        BigInteger z2Cu = (z2Sq * p2.Z) % P;
        BigInteger s1 = (p1.Y * z2Cu) % P;
        BigInteger s2 = (p2.Y * z1Cu) % P;

        if (u1 == u2)
        {
            return s1 == s2
                ? JacobianDouble(p1)
                : (BigInteger.Zero, BigInteger.One, BigInteger.Zero);
        }

        BigInteger h = ModP(u2 - u1);
        BigInteger r = ModP(s2 - s1);
        BigInteger h2 = (h * h) % P;
        BigInteger h3 = (h2 * h) % P;
        BigInteger u1h2 = (u1 * h2) % P;

        BigInteger x3 = ModP((r * r) - h3 - (2 * u1h2));
        BigInteger y3 = ModP(r * (u1h2 - x3) - (s1 * h3));
        BigInteger z3 = (h * p1.Z * p2.Z) % P;
        return (x3, y3, z3);
    }

    private static (BigInteger X, BigInteger Y, bool IsInfinity) JacobianToAffine(
        (BigInteger X, BigInteger Y, BigInteger Z) p)
    {
        if (p.Z.IsZero)
        {
            return (BigInteger.Zero, BigInteger.Zero, true);
        }

        BigInteger zInv = ModInverseP(p.Z);
        BigInteger zInv2 = (zInv * zInv) % P;
        BigInteger zInv3 = (zInv2 * zInv) % P;
        BigInteger x = ModP(p.X * zInv2);
        BigInteger y = ModP(p.Y * zInv3);
        return (x, y, false);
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

    public static bool IsCanonicalHex64(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < 64; i++)
        {
            char ch = hex[i];
            bool isDigit = ch >= '0' && ch <= '9';
            bool isLowerHex = ch >= 'a' && ch <= 'f';
            if (!isDigit && !isLowerHex)
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryFromCanonicalHex64(string? hex, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (!IsCanonicalHex64(hex))
        {
            return false;
        }

        byte[] bytes = Convert.FromHexString(hex!);
        value = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        return true;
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

        if (trimmed.Length == 0 || trimmed.Length > 64)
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
