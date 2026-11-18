namespace Tessera.Api.Crypto;

/// <summary>
/// Differential geo-indistinguishability mechanism using planar Laplace noise via the W_{-1} Lambert branch.
/// </summary>
public static class GeoIndistinguishability
{
    private const double EarthRadiusMeters = 6371000.0;

    public static (double NoisyLat, double NoisyLon, double RadiusMeters) ApplyPlanarLaplace(
        double lat,
        double lon,
        double epsilon = 0.025)
    {
        if (epsilon <= 0.0 || double.IsNaN(epsilon) || double.IsInfinity(epsilon))
        {
            throw new ArgumentOutOfRangeException(nameof(epsilon), "Privacy budget epsilon must be positive and finite.");
        }

        double theta = Random.Shared.NextDouble() * (2.0 * Math.PI);
        double u = 1e-12 + Random.Shared.NextDouble() * (1.0 - 2e-12);
        double x = (u - 1.0) / Math.E;

        double w = SolveLambertWMinus1(x);
        double radiusMeters = Math.Max(0.0, -(w + 1.0) / epsilon);

        double dLat = (radiusMeters * Math.Cos(theta)) / EarthRadiusMeters * (180.0 / Math.PI);
        double cosLat = Math.Cos(lat * Math.PI / 180.0);
        double safeCosLat = Math.Abs(cosLat) < 1e-6 ? 1e-6 : Math.Abs(cosLat);
        double dLon = (radiusMeters * Math.Sin(theta)) / (EarthRadiusMeters * safeCosLat) * (180.0 / Math.PI);

        return (lat + dLat, lon + dLon, radiusMeters);
    }

    private static double SolveLambertWMinus1(double x)
    {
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
