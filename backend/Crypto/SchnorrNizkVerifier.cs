using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Tessera.Api.Domain;

namespace Tessera.Api.Crypto;

/// <summary>
/// Non-interactive zero-knowledge Schnorr + Chaum-Pedersen DLEQ proof generator and verifier
/// over NIST P-256 with verifiable epoch-scoped nullifiers.
/// </summary>
public static partial class SchnorrNizkVerifier
{
    public const string NullifierGeneratorDomainTag = "TESSERA-NULLIFIER-GEN-V1";
    public const string NullifierHashDomainTag = "TESSERA-NULLIFIER-V1";
    public const string DleqChallengeDomainTag = "TESSERA-DLEQ-P256-V1";
    public const string PayloadPrefix = "TESSERA-V2";

    [GeneratedRegex(@"^HEX--?\d+--?\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex HexIdRegex();

    public static string BuildCanonicalPayload(
        string hexId,
        double noisyLat,
        double noisyLon,
        KinematicState state,
        long epochBucket,
        string? targetPoiId = null,
        string? targetVehicleId = null,
        double magVariance = 0.0,
        double[]? accelMagnitude64 = null,
        double[]? rssiSamplesDbm = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hexId);
        if (!HexIdRegex().IsMatch(hexId))
        {
            throw new ArgumentException("Invalid HexId format; expected HEX-<q>-<r> without delimiters.", nameof(hexId));
        }

        if (!double.IsFinite(noisyLat) || noisyLat < -90.0 || noisyLat > 90.0)
        {
            throw new ArgumentOutOfRangeException(nameof(noisyLat), "Latitude must be finite within [-90, 90].");
        }

        if (!double.IsFinite(noisyLon) || noisyLon < -180.0 || noisyLon > 180.0)
        {
            throw new ArgumentOutOfRangeException(nameof(noisyLon), "Longitude must be finite within [-180, 180].");
        }

        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state), "Undefined KinematicState.");
        }

        string poi = SanitizeOptionalId(targetPoiId, nameof(targetPoiId));
        string veh = SanitizeOptionalId(targetVehicleId, nameof(targetVehicleId));
        double cleanMagVar = double.IsFinite(magVariance) && magVariance >= 0.0 ? magVariance : 0.0;

        string accelDigest = ComputeSampleDigest4(accelMagnitude64);
        string rssiDigest = ComputeSampleDigest4(rssiSamplesDbm);

        return FormattableString.Invariant(
            $"{PayloadPrefix}|{hexId}|{FormatFixed6(noisyLat)}|{FormatFixed6(noisyLon)}|{(int)state}|{epochBucket}|{poi}|{veh}|{FormatFixed6(cleanMagVar)}|{accelDigest}|{rssiDigest}");
    }

    public static SchnorrProofDto GenerateProof(
        BigInteger secretKeyX,
        string payloadCanonical,
        string hexId,
        long epochBucket)
    {
        ArgumentNullException.ThrowIfNull(payloadCanonical);
        ArgumentException.ThrowIfNullOrWhiteSpace(hexId);
        if (!HexIdRegex().IsMatch(hexId))
        {
            throw new ArgumentException("Invalid HexId format.", nameof(hexId));
        }

        if (secretKeyX <= BigInteger.Zero || secretKeyX >= P256Curve.N)
        {
            throw new ArgumentOutOfRangeException(nameof(secretKeyX), "Secret key x must be strictly within [1, N - 1].");
        }

        var g = P256Curve.GetGenerator();
        var h = P256Curve.HashToP256(NullifierGeneratorDomainTag, epochBucket, hexId);
        var p = P256Curve.Multiply(g, secretKeyX);
        var u = P256Curve.Multiply(h, secretKeyX);
        if (p.IsInfinity || u.IsInfinity)
        {
            throw new InvalidOperationException("Derived public or nullifier point is infinity.");
        }

        string nullifier = ComputeNullifierHash(u.X, u.Y);

        Span<byte> kBytes = stackalloc byte[32];
        while (true)
        {
            RandomNumberGenerator.Fill(kBytes);
            BigInteger k = new BigInteger((ReadOnlySpan<byte>)kBytes, isUnsigned: true, isBigEndian: true);
            if (k < BigInteger.One || k >= P256Curve.N)
            {
                continue;
            }

            var r1 = P256Curve.Multiply(g, k);
            var r2 = P256Curve.Multiply(h, k);
            if (r1.IsInfinity || r2.IsInfinity)
            {
                continue;
            }

            BigInteger c = HashDleqChallenge(g, h, p, u, r1, r2, nullifier, payloadCanonical);
            if (c.IsZero)
            {
                continue;
            }

            BigInteger z = (k + c * secretKeyX) % P256Curve.N;
            if (z.IsZero)
            {
                continue;
            }

            return new SchnorrProofDto(
                PublicKey: new EcPointDto(P256Curve.ToHex64(p.X), P256Curve.ToHex64(p.Y)),
                CommitmentR: new EcPointDto(P256Curve.ToHex64(r1.X), P256Curve.ToHex64(r1.Y)),
                ChallengeHex: P256Curve.ToHex64(c),
                ResponseZHex: P256Curve.ToHex64(z),
                NullifierHash: nullifier,
                EpochBucket: epochBucket,
                NullifierPoint: new EcPointDto(P256Curve.ToHex64(u.X), P256Curve.ToHex64(u.Y)),
                CommitmentR2: new EcPointDto(P256Curve.ToHex64(r2.X), P256Curve.ToHex64(r2.Y)));
        }
    }

    public static bool VerifyProof(SchnorrProofDto proof, string payloadCanonical)
    {
        if (proof is null ||
            proof.PublicKey is null ||
            proof.CommitmentR is null ||
            proof.NullifierPoint is null ||
            proof.CommitmentR2 is null ||
            payloadCanonical is null ||
            !P256Curve.IsCanonicalHex64(proof.NullifierHash))
        {
            return false;
        }

        if (!TryParseCanonicalPayloadMeta(payloadCanonical, out string hexId, out long payloadEpoch) ||
            payloadEpoch != proof.EpochBucket)
        {
            return false;
        }

        if (!P256Curve.TryFromCanonicalHex64(proof.PublicKey.XHex, out BigInteger px) ||
            !P256Curve.TryFromCanonicalHex64(proof.PublicKey.YHex, out BigInteger py) ||
            !P256Curve.TryFromCanonicalHex64(proof.CommitmentR.XHex, out BigInteger r1x) ||
            !P256Curve.TryFromCanonicalHex64(proof.CommitmentR.YHex, out BigInteger r1y) ||
            !P256Curve.TryFromCanonicalHex64(proof.NullifierPoint.XHex, out BigInteger ux) ||
            !P256Curve.TryFromCanonicalHex64(proof.NullifierPoint.YHex, out BigInteger uy) ||
            !P256Curve.TryFromCanonicalHex64(proof.CommitmentR2.XHex, out BigInteger r2x) ||
            !P256Curve.TryFromCanonicalHex64(proof.CommitmentR2.YHex, out BigInteger r2y) ||
            !P256Curve.TryFromCanonicalHex64(proof.ChallengeHex, out BigInteger c) ||
            !P256Curve.TryFromCanonicalHex64(proof.ResponseZHex, out BigInteger z))
        {
            return false;
        }

        if (!P256Curve.IsOnCurve(px, py) ||
            !P256Curve.IsOnCurve(r1x, r1y) ||
            !P256Curve.IsOnCurve(ux, uy) ||
            !P256Curve.IsOnCurve(r2x, r2y))
        {
            return false;
        }

        if (c <= BigInteger.Zero || c >= P256Curve.N ||
            z <= BigInteger.Zero || z >= P256Curve.N)
        {
            return false;
        }

        string expectedNullifier = ComputeNullifierHash(ux, uy);
        if (!string.Equals(proof.NullifierHash, expectedNullifier, StringComparison.Ordinal))
        {
            return false;
        }

        var g = P256Curve.GetGenerator();
        var h = P256Curve.HashToP256(NullifierGeneratorDomainTag, proof.EpochBucket, hexId);
        var p = (px, py, false);
        var u = (ux, uy, false);
        var r1 = (r1x, r1y, false);
        var r2 = (r2x, r2y, false);

        BigInteger expectedC = HashDleqChallenge(g, h, p, u, r1, r2, proof.NullifierHash, payloadCanonical);
        if (c != expectedC)
        {
            return false;
        }

        var lhs1 = P256Curve.Multiply(g, z);
        var rhs1 = P256Curve.Add(r1, P256Curve.Multiply(p, c));
        if (lhs1.IsInfinity || rhs1.IsInfinity || lhs1.X != rhs1.X || lhs1.Y != rhs1.Y)
        {
            return false;
        }

        var lhs2 = P256Curve.Multiply(h, z);
        var rhs2 = P256Curve.Add(r2, P256Curve.Multiply(u, c));
        return !lhs2.IsInfinity && !rhs2.IsInfinity && lhs2.X == rhs2.X && lhs2.Y == rhs2.Y;
    }

    private static string ComputeNullifierHash(BigInteger ux, BigInteger uy)
    {
        string input = string.Concat(NullifierHashDomainTag, "|", P256Curve.ToHex64(ux), "|", P256Curve.ToHex64(uy));
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static BigInteger HashDleqChallenge(
        (BigInteger X, BigInteger Y, bool IsInfinity) g,
        (BigInteger X, BigInteger Y, bool IsInfinity) h,
        (BigInteger X, BigInteger Y, bool IsInfinity) p,
        (BigInteger X, BigInteger Y, bool IsInfinity) u,
        (BigInteger X, BigInteger Y, bool IsInfinity) r1,
        (BigInteger X, BigInteger Y, bool IsInfinity) r2,
        string nullifier,
        string payloadCanonical)
    {
        string transcript = string.Concat(
            DleqChallengeDomainTag, "|",
            P256Curve.ToHex64(g.X), "|", P256Curve.ToHex64(g.Y), "|",
            P256Curve.ToHex64(h.X), "|", P256Curve.ToHex64(h.Y), "|",
            P256Curve.ToHex64(p.X), "|", P256Curve.ToHex64(p.Y), "|",
            P256Curve.ToHex64(u.X), "|", P256Curve.ToHex64(u.Y), "|",
            P256Curve.ToHex64(r1.X), "|", P256Curve.ToHex64(r1.Y), "|",
            P256Curve.ToHex64(r2.X), "|", P256Curve.ToHex64(r2.Y), "|",
            nullifier, "|",
            payloadCanonical);

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(transcript));
        return new BigInteger(digest, isUnsigned: true, isBigEndian: true) % P256Curve.N;
    }

    private static bool TryParseCanonicalPayloadMeta(string payloadCanonical, out string hexId, out long epochBucket)
    {
        hexId = string.Empty;
        epochBucket = 0;

        string[] parts = payloadCanonical.Split('|');
        if (parts.Length != 11 || !string.Equals(parts[0], PayloadPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!HexIdRegex().IsMatch(parts[1]))
        {
            return false;
        }

        if (!long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out epochBucket))
        {
            return false;
        }

        hexId = parts[1];
        return true;
    }

    private static string SanitizeOptionalId(string? id, string paramName)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return string.Empty;
        }

        string trimmed = id.Trim();
        if (trimmed.Contains('|') || trimmed.Length > 128)
        {
            throw new ArgumentException("Identifier contains invalid delimiter or exceeds length.", paramName);
        }

        return trimmed;
    }

    public static string FormatFixed6(double value) => FormatFixed(value, 6, 1_000_000.0, 1_000_000L);

    public static string FormatFixed4(double value) => FormatFixed(value, 4, 10_000.0, 10_000L);

    private static string FormatFixed(double value, int decimals, double scale, long scaleInt)
    {
        if (!double.IsFinite(value))
        {
            return decimals == 4 ? "0.0000" : "0.000000";
        }

        double abs = Math.Abs(value);
        if (abs > 1e11)
        {
            ulong bits = BitConverter.DoubleToUInt64Bits(value);
            return "f64:" + bits.ToString("x16", CultureInfo.InvariantCulture);
        }

        long q = (long)Math.Floor(abs * scale + 0.5);
        if (q == 0)
        {
            return decimals == 4 ? "0.0000" : "0.000000";
        }

        string sign = value < 0.0 ? "-" : string.Empty;
        long intPart = q / scaleInt;
        long fracPart = q % scaleInt;
        return string.Concat(
            sign,
            intPart.ToString(CultureInfo.InvariantCulture),
            ".",
            fracPart.ToString(CultureInfo.InvariantCulture).PadLeft(decimals, '0'));
    }

    private static string ComputeSampleDigest4(double[]? samples)
    {
        if (samples is null || samples.Length == 0)
        {
            return Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())).ToLowerInvariant();
        }

        var sb = new StringBuilder(samples.Length * 10);
        for (int i = 0; i < samples.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            double v = double.IsFinite(samples[i]) ? samples[i] : 0.0;
            sb.Append(FormatFixed4(v));
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }
}
