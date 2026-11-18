using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Tessera.Api.Domain;

namespace Tessera.Api.Crypto;

/// <summary>
/// Non-interactive zero-knowledge Schnorr proof generator and verifier over NIST P-256 with epoch-scoped nullifiers.
/// </summary>
public static class SchnorrNizkVerifier
{
    public static string BuildCanonicalPayload(
        string hexId,
        double noisyLat,
        double noisyLon,
        KinematicState state,
        long epochBucket)
    {
        ArgumentNullException.ThrowIfNull(hexId);
        return FormattableString.Invariant($"{hexId}|{noisyLat:F6}|{noisyLon:F6}|{(int)state}|{epochBucket}");
    }

    public static SchnorrProofDto GenerateProof(
        BigInteger secretKeyX,
        string payloadCanonical,
        string hexId,
        long epochBucket)
    {
        ArgumentNullException.ThrowIfNull(payloadCanonical);
        ArgumentNullException.ThrowIfNull(hexId);

        BigInteger x = ((secretKeyX % P256Curve.N) + P256Curve.N) % P256Curve.N;
        if (x.IsZero)
        {
            x = BigInteger.One;
        }

        var g = P256Curve.GetGenerator();
        var p = P256Curve.Multiply(g, x);

        string nullifierInput = FormattableString.Invariant($"{P256Curve.ToHex64(x)}|{epochBucket}|{hexId}");
        byte[] nullifierDigest = SHA256.HashData(Encoding.UTF8.GetBytes(nullifierInput));
        string nullifier = Convert.ToHexString(nullifierDigest).ToLowerInvariant();

        Span<byte> kBytes = stackalloc byte[32];
        while (true)
        {
            RandomNumberGenerator.Fill(kBytes);
            BigInteger k = new BigInteger((ReadOnlySpan<byte>)kBytes, isUnsigned: true, isBigEndian: true);
            if (k < BigInteger.One || k >= P256Curve.N)
            {
                continue;
            }

            var r = P256Curve.Multiply(g, k);
            if (r.IsInfinity)
            {
                continue;
            }

            BigInteger c = HashChallenge(r.X, r.Y, p.X, p.Y, nullifier, payloadCanonical);
            if (c.IsZero)
            {
                continue;
            }

            BigInteger z = (k + c * x) % P256Curve.N;
            if (z.IsZero)
            {
                continue;
            }

            return new SchnorrProofDto(
                new EcPointDto(P256Curve.ToHex64(p.X), P256Curve.ToHex64(p.Y)),
                new EcPointDto(P256Curve.ToHex64(r.X), P256Curve.ToHex64(r.Y)),
                P256Curve.ToHex64(c),
                P256Curve.ToHex64(z),
                nullifier,
                epochBucket);
        }
    }

    public static bool VerifyProof(SchnorrProofDto proof, string payloadCanonical)
    {
        if (proof is null ||
            proof.PublicKey is null ||
            proof.CommitmentR is null ||
            payloadCanonical is null ||
            string.IsNullOrWhiteSpace(proof.NullifierHash))
        {
            return false;
        }

        if (!P256Curve.TryFromHex(proof.PublicKey.XHex, out BigInteger px) ||
            !P256Curve.TryFromHex(proof.PublicKey.YHex, out BigInteger py) ||
            !P256Curve.TryFromHex(proof.CommitmentR.XHex, out BigInteger rx) ||
            !P256Curve.TryFromHex(proof.CommitmentR.YHex, out BigInteger ry) ||
            !P256Curve.TryFromHex(proof.ChallengeHex, out BigInteger c) ||
            !P256Curve.TryFromHex(proof.ResponseZHex, out BigInteger z))
        {
            return false;
        }

        if (px.Sign < 0 || px >= P256Curve.P ||
            py.Sign < 0 || py >= P256Curve.P ||
            rx.Sign < 0 || rx >= P256Curve.P ||
            ry.Sign < 0 || ry >= P256Curve.P)
        {
            return false;
        }

        if (!P256Curve.IsOnCurve(px, py) || !P256Curve.IsOnCurve(rx, ry))
        {
            return false;
        }

        if (c <= BigInteger.Zero || c >= P256Curve.N ||
            z <= BigInteger.Zero || z >= P256Curve.N)
        {
            return false;
        }

        BigInteger expectedC = HashChallenge(rx, ry, px, py, proof.NullifierHash, payloadCanonical);
        if (c != expectedC)
        {
            return false;
        }

        var lhs = P256Curve.Multiply(P256Curve.GetGenerator(), z);
        var cP = P256Curve.Multiply((px, py, false), c);
        var rhs = P256Curve.Add((rx, ry, false), cP);

        return !lhs.IsInfinity && !rhs.IsInfinity && lhs.X == rhs.X && lhs.Y == rhs.Y;
    }

    private static BigInteger HashChallenge(
        BigInteger rx,
        BigInteger ry,
        BigInteger px,
        BigInteger py,
        string nullifier,
        string payloadCanonical)
    {
        string transcript = string.Concat(
            P256Curve.ToHex64(rx), "|",
            P256Curve.ToHex64(ry), "|",
            P256Curve.ToHex64(px), "|",
            P256Curve.ToHex64(py), "|",
            nullifier, "|",
            payloadCanonical);

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(transcript));
        return new BigInteger(digest, isUnsigned: true, isBigEndian: true) % P256Curve.N;
    }
}
