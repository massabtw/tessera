using System.Security.Cryptography;

namespace Tessera.Api.Crypto;

/// <summary>
/// Differential geo-indistinguishability mechanism using planar Laplace noise via the W_{-1} Lambert branch.
/// </summary>
public static class GeoIndistinguishability
{
    private const double EarthRadiusMeters = 6371000.0;
    public const double MinEpsilon = 1e-9;

    public static (double NoisyLat, double NoisyLon, double RadiusMeters) ApplyPlanarLaplace(
        double lat,
        double lon,
        double epsilon = 0.025)
    {
        if (!double.IsFinite(lat) || lat < -90.0 || lat > 90.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lat), "Latitude must be finite within [-90, 90].");
        }

        if (!double.IsFinite(lon) || lon < -180.0 || lon > 180.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lon), "Longitude must be finite within [-180, 180].");
        }

        if (!double.IsFinite(epsilon) || epsilon < MinEpsilon)
        {
            throw new ArgumentOutOfRangeException(nameof(epsilon), $"Privacy budget epsilon must be finite and >= {MinEpsilon}.");
        }

        double theta = NextCryptoUniform() * (2.0 * Math.PI);
        double u = 1e-12 + NextCryptoUniform() * (1.0 - 2e-12);
        double x = (u - 1.0) / Math.E;

        double w = SolveLambertWMinus1(x);
        double radiusMeters = Math.Max(0.0, -(w + 1.0) / epsilon);
        if (!double.IsFinite(radiusMeters))
        {
            throw new ArgumentOutOfRangeException(nameof(epsilon), "Privacy budget epsilon caused non-finite Laplace radius.");
        }

        double dLat = (radiusMeters * Math.Cos(theta)) / EarthRadiusMeters * (180.0 / Math.PI);
        double cosLat = Math.Cos(lat * Math.PI / 180.0);
        double safeCosLat = Math.Abs(cosLat) < 1e-6 ? 1e-6 : Math.Abs(cosLat);
        double dLon = (radiusMeters * Math.Sin(theta)) / (EarthRadiusMeters * safeCosLat) * (180.0 / Math.PI);

        double noisyLat = Math.Clamp(lat + dLat, -90.0, 90.0);
        double rawLon = lon + dLon;
        double noisyLon = (((rawLon + 180.0) % 360.0) + 360.0) % 360.0 - 180.0;
        if (!double.IsFinite(noisyLat) || !double.IsFinite(noisyLon))
        {
            throw new InvalidOperationException("Perturbed coordinates must be finite.");
        }

        return (noisyLat, noisyLon, radiusMeters);
    }

    private static double NextCryptoUniform()
    {
        Span<byte> buf = stackalloc byte[8];
        RandomNumberGenerator.Fill(buf);
        ulong bits = BitConverter.ToUInt64(buf) >> 11;
        return bits * (1.0 / (1UL << 53));
    }

    private static double SolveLambertWMinus1(double x)
    {
        double negInvE = -1.0 / Math.E;
        if (!double.IsFinite(x) || x <= negInvE || x >= 0.0)
        {
            return -1.0;
        }

        double w;
        if (x > -0.25)
        {
            double l1 = Math.Log(-x);
            double l2 = Math.Log(-l1);
            w = l1 - l2 + (l2 / l1);
        }
        else
        {
            double p = Math.Sqrt(Math.Max(0.0, 2.0 * (1.0 + Math.E * x)));
            w = -1.0 - p - (p * p) / 3.0;
        }

        if (w > -1.000001)
        {
            w = -1.000001;
        }

        for (int i = 0; i < 8; i++)
        {
            double expW = Math.Exp(w);
            double fx = w * expW - x;
            double fpx = expW * (w + 1.0);
            if (Math.Abs(fpx) < 1e-18)
            {
                break;
            }

            double nextW = w - fx / fpx;
            w = nextW <= -1.000001 ? nextW : -1.000001;
        }

        return w;
    }
}
