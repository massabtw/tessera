using Tessera.Api.Domain;

namespace Tessera.Api.SignalProcessing;

/// <summary>
/// 64-point Cooley-Tukey Radix-2 FFT gait and chassis vibration feature extractor at 16 Hz sample rate.
/// </summary>
public static class Radix2Fft
{
    private const int WindowSize = 64;
    private const int HalfSpectrumSize = 32;

    public static GaitFeatures ExtractFeatures(double[] accel64, double magVariance)
    {
        double[] m = new double[WindowSize];
        if (accel64 is { Length: > 0 })
        {
            int copyLen = Math.Min(WindowSize, accel64.Length);
            double lastValid = 0.0;
            for (int i = 0; i < copyLen; i++)
            {
                double v = accel64[i];
                double safe = double.IsFinite(v) ? Math.Clamp(v, -1e4, 1e4) : lastValid;
                m[i] = safe;
                lastValid = safe;
            }

            // DC-hold pad short arrays with the final sample to avoid injecting an artificial HPF step transient.
            for (int i = copyLen; i < WindowSize; i++)
            {
                m[i] = lastValid;
            }
        }

        // High-pass gravity removal filter: y[0] = 0, y[n] = 0.90 * (y[n-1] + m[n] - m[n-1])
        double[] y = new double[WindowSize];
        for (int n = 1; n < WindowSize; n++)
        {
            y[n] = 0.90 * (y[n - 1] + m[n] - m[n - 1]);
        }

        // Compute micro-step duty cycle across 8 non-overlapping 8-sample sub-windows of |y[n]|
        int microStepWindows = 0;
        for (int wIdx = 0; wIdx < 8; wIdx++)
        {
            int offset = wIdx * 8;
            double sumSq = 0.0;
            double peak = 0.0;
            for (int s = 0; s < 8; s++)
            {
                double absVal = Math.Abs(y[offset + s]);
                sumSq += absVal * absVal;
                if (absVal > peak)
                {
                    peak = absVal;
                }
            }

            double rms = Math.Sqrt(sumSq / 8.0);
            if (rms > 0.09 && peak < 1.8)
            {
                microStepWindows++;
            }
        }

        double microStepDutyCycle = microStepWindows / 8.0;
        if (double.IsFinite(magVariance) && magVariance > 0.03 && magVariance < 0.65 && microStepDutyCycle == 0.0)
        {
            // Capture gentle low-amplitude postural swaying reflected in magnetometer variance
            microStepDutyCycle = Math.Clamp(magVariance * 0.5, 0.0, 0.375);
        }

        // Apply Hann window before FFT
        double[] real = new double[WindowSize];
        double[] imag = new double[WindowSize];
        for (int n = 0; n < WindowSize; n++)
        {
            double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * n / (WindowSize - 1)));
            real[n] = y[n] * hann;
        }

        InPlaceRadix2Fft(real, imag);

        double[] spectrum32 = new double[HalfSpectrumSize];
        double[] power32 = new double[HalfSpectrumSize];

        for (int k = 0; k < HalfSpectrumSize; k++)
        {
            double magRaw = Math.Sqrt(real[k] * real[k] + imag[k] * imag[k]);
            double scale = k == 0 ? 1.0 / WindowSize : 2.0 / WindowSize;
            double mag = magRaw * scale;
            spectrum32[k] = mag;
            power32[k] = mag * mag;
        }

        // 0.5 - 2.25 Hz -> bins k = 2..9 (df = 16 / 64 = 0.25 Hz)
        double stepBandEnergy = 0.0;
        for (int k = 2; k <= 9; k++)
        {
            stepBandEnergy += power32[k];
        }

        // 3.5 - 7.5 Hz -> bins k = 14..30
        double chassisBandEnergy = 0.0;
        for (int k = 14; k <= 30; k++)
        {
            chassisBandEnergy += power32[k];
        }

        // Normalized Shannon entropy of positive bins k = 1..31
        double totalPosPower = 0.0;
        for (int k = 1; k < HalfSpectrumSize; k++)
        {
            totalPosPower += power32[k];
        }

        double spectralEntropy = 0.0;
        if (totalPosPower > 1e-12)
        {
            double entropy = 0.0;
            for (int k = 1; k < HalfSpectrumSize; k++)
            {
                double pk = power32[k] / totalPosPower;
                if (pk > 1e-15)
                {
                    entropy -= pk * Math.Log(pk);
                }
            }

            spectralEntropy = Math.Clamp(entropy / Math.Log(HalfSpectrumSize - 1), 0.0, 1.0);
        }

        return new GaitFeatures(
            stepBandEnergy,
            chassisBandEnergy,
            spectralEntropy,
            microStepDutyCycle,
            spectrum32);
    }

    private static void InPlaceRadix2Fft(double[] real, double[] imag)
    {
        int n = real.Length;
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }

            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }

            j |= bit;
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2.0 * Math.PI / len;
            double wLenRe = Math.Cos(angle);
            double wLenIm = Math.Sin(angle);
            int half = len >> 1;

            for (int start = 0; start < n; start += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int evenIdx = start + k;
                    int oddIdx = evenIdx + half;

                    double oddRe = real[oddIdx] * wRe - imag[oddIdx] * wIm;
                    double oddIm = real[oddIdx] * wIm + imag[oddIdx] * wRe;

                    real[oddIdx] = real[evenIdx] - oddRe;
                    imag[oddIdx] = imag[evenIdx] - oddIm;
                    real[evenIdx] += oddRe;
                    imag[evenIdx] += oddIm;

                    double nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }
}
