using Tessera.Api.Domain;

namespace Tessera.Api.SignalProcessing;

/// <summary>
/// 4-state Hidden Markov Model kinematic classifier using Forward recursion over spectral and variance emissions.
/// </summary>
public class KinematicHmmClassifier
{
    private const int StateCount = 4;
    private const double MinProbFloor = 1e-9;

    // State order: Idle (0), Queueing (1), Walking (2), InTransit (3)
    private static readonly double[,] TransitionMatrix =
    {
        { 0.76, 0.12, 0.08, 0.04 },
        { 0.10, 0.76, 0.10, 0.04 },
        { 0.06, 0.10, 0.78, 0.06 },
        { 0.05, 0.05, 0.08, 0.82 }
    };

    // Emission means over [sqrt(StepBandEnergy), sqrt(ChassisBandEnergy), MicroStepDutyCycle, SpectralEntropy, sqrt(magVariance)]
    private static readonly double[][] EmissionMeans =
    {
        new[] { 0.02, 0.02, 0.02, 0.55, 0.03 }, // Idle
        new[] { 0.14, 0.07, 0.48, 0.70, 0.18 }, // Queueing
        new[] { 0.95, 0.10, 0.60, 0.38, 0.90 }, // Walking
        new[] { 0.12, 0.95, 0.25, 0.52, 0.95 }  // InTransit
    };

    private static readonly double[][] EmissionSigmas =
    {
        new[] { 0.12, 0.12, 0.12, 0.65, 0.12 }, // Idle
        new[] { 0.15, 0.14, 0.22, 0.28, 0.20 }, // Queueing
        new[] { 0.45, 0.18, 0.50, 0.24, 0.55 }, // Walking
        new[] { 0.20, 0.45, 0.35, 0.28, 0.55 }  // InTransit
    };

    private readonly object _lock = new();
    private readonly double[] _alpha = { 0.25, 0.25, 0.25, 0.25 };

    public KinematicHmmClassifier()
    {
    }

    public KinematicState Update(GaitFeatures f, double magVariance)
    {
        ArgumentNullException.ThrowIfNull(f);

        double safeStep = Math.Clamp(Math.Sqrt(Math.Max(0.0, double.IsFinite(f.StepBandEnergy) ? f.StepBandEnergy : 0.0)), 0.0, 1e6);
        double safeChassis = Math.Clamp(Math.Sqrt(Math.Max(0.0, double.IsFinite(f.ChassisBandEnergy) ? f.ChassisBandEnergy : 0.0)), 0.0, 1e6);
        double safeDuty = Math.Clamp(double.IsFinite(f.MicroStepDutyCycle) ? f.MicroStepDutyCycle : 0.0, 0.0, 1.0);
        double safeEntropy = Math.Clamp(double.IsFinite(f.SpectralEntropy) ? f.SpectralEntropy : 0.5, 0.0, 1.0);
        double safeVar = Math.Clamp(Math.Sqrt(Math.Max(0.0, double.IsFinite(magVariance) ? magVariance : 0.0)), 0.0, 1e6);

        Span<double> obs = stackalloc double[5]
        {
            safeStep,
            safeChassis,
            safeDuty,
            safeEntropy,
            safeVar
        };

        Span<double> logEmits = stackalloc double[StateCount];
        double maxLogEmit = double.NegativeInfinity;

        for (int state = 0; state < StateCount; state++)
        {
            double logProb = 0.0;
            double[] means = EmissionMeans[state];
            double[] sigmas = EmissionSigmas[state];
            for (int d = 0; d < 5; d++)
            {
                double sigma = sigmas[d];
                double z = (obs[d] - means[d]) / sigma;
                logProb -= 0.5 * z * z + Math.Log(sigma);
            }

            logEmits[state] = logProb;
            if (logProb > maxLogEmit)
            {
                maxLogEmit = logProb;
            }
        }

        lock (_lock)
        {
            Span<double> nextAlpha = stackalloc double[StateCount];
            double sum = 0.0;
            bool finiteMax = double.IsFinite(maxLogEmit);

            for (int j = 0; j < StateCount; j++)
            {
                double predicted = 0.0;
                for (int i = 0; i < StateCount; i++)
                {
                    double a = double.IsFinite(_alpha[i]) ? _alpha[i] : 0.25;
                    predicted += a * TransitionMatrix[i, j];
                }

                double emission = 1.0;
                if (finiteMax)
                {
                    double diff = logEmits[j] - maxLogEmit;
                    emission = double.IsFinite(diff) ? Math.Exp(diff) : 0.0;
                }

                double val = Math.Max(predicted * emission, MinProbFloor);
                if (!double.IsFinite(val))
                {
                    val = MinProbFloor;
                }

                nextAlpha[j] = val;
                sum += val;
            }

            if (!double.IsFinite(sum) || sum <= 0.0)
            {
                for (int j = 0; j < StateCount; j++)
                {
                    _alpha[j] = 0.25;
                }

                return KinematicState.Idle;
            }

            double normSum = 0.0;
            for (int j = 0; j < StateCount; j++)
            {
                _alpha[j] = Math.Max(nextAlpha[j] / sum, MinProbFloor);
                normSum += _alpha[j];
            }

            if (!double.IsFinite(normSum) || normSum <= 0.0)
            {
                for (int j = 0; j < StateCount; j++)
                {
                    _alpha[j] = 0.25;
                }

                return KinematicState.Idle;
            }

            int bestState = 0;
            double bestProb = -1.0;
            for (int j = 0; j < StateCount; j++)
            {
                _alpha[j] /= normSum;
                if (_alpha[j] > bestProb)
                {
                    bestProb = _alpha[j];
                    bestState = j;
                }
            }

            return (KinematicState)bestState;
        }
    }
}
