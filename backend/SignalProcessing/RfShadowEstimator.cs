namespace Tessera.Api.SignalProcessing;

/// <summary>
/// Crowd RF shadow density estimator from 2.4 GHz RSSI variance and multipath shadowing kurtosis.
/// </summary>
public static class RfShadowEstimator
{
    public static double EstimateDensity(double[] rssiSamplesDbm)
    {
        if (rssiSamplesDbm is null || rssiSamplesDbm.Length == 0)
        {
            return 0.1;
        }

        int count = 0;
        double sum = 0.0;
        for (int i = 0; i < rssiSamplesDbm.Length; i++)
        {
            double v = rssiSamplesDbm[i];
            if (double.IsFinite(v))
            {
                sum += Math.Clamp(v, -130.0, 20.0);
                count++;
            }
        }

        if (count == 0)
        {
            return 0.1;
        }

        if (count == 1)
        {
            return 0.11;
        }

        double mean = sum / count;
        double sumSq = 0.0;
        double sumQuad = 0.0;

        for (int i = 0; i < rssiSamplesDbm.Length; i++)
        {
            double v = rssiSamplesDbm[i];
            if (!double.IsFinite(v))
            {
                continue;
            }

            double clamped = Math.Clamp(v, -130.0, 20.0);
            double diff = clamped - mean;
            double d2 = diff * diff;
            sumSq += d2;
            sumQuad += d2 * d2;
        }

        double sigma2 = sumSq / count;
        double excessKurtosis = 0.0;
        if (sigma2 > 1e-6 && count >= 4 && double.IsFinite(sigma2))
        {
            double m4 = sumQuad / count;
            double denom = sigma2 * sigma2;
            if (double.IsFinite(m4) && double.IsFinite(denom) && denom > 0.0)
            {
                double rawKurtosis = m4 / denom;
                if (double.IsFinite(rawKurtosis))
                {
                    excessKurtosis = Math.Max(0.0, rawKurtosis - 3.0);
                }
            }
        }

        double logit = Math.Clamp(-2.1 + 0.065 * sigma2 + 0.32 * excessKurtosis, -20.0, 20.0);
        return 1.0 / (1.0 + Math.Exp(-logit));
    }
}
