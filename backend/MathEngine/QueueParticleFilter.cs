using Tessera.Api.Domain;

namespace Tessera.Api.MathEngine;

/// <summary>
/// Bootstrap Particle Filter estimating latent queue length L_t, service rate mu_t,
/// and sensing penetration p_t for an M_t/M_t/c urban queue.
/// </summary>
public sealed class QueueParticleFilter
{
    private const int MaxFactorialTable = 2048;
    private static readonly double[] LogFactorials = BuildLogFactorials();

    private readonly object _sync = new();
    private readonly Random _rng = new();
    private readonly int _particleCount;

    private readonly double[] _length;
    private readonly double[] _mu;
    private readonly double[] _penetration;
    private readonly double[] _weights;

    private readonly double[] _nextLength;
    private readonly double[] _nextMu;
    private readonly double[] _nextPenetration;
    private readonly double[] _logWeights;
    private readonly double[] _particleWaits;
    private readonly int[] _sortIndices;

    private bool _hasStepped;

    public QueueParticleFilter(int particleCount = 250, double initialServiceRatePerMin = 1.8)
    {
        _particleCount = Math.Max(16, particleCount);
        double baseMu = double.IsFinite(initialServiceRatePerMin)
            ? Math.Clamp(initialServiceRatePerMin, 0.2, 15.0)
            : 1.8;

        _length = new double[_particleCount];
        _mu = new double[_particleCount];
        _penetration = new double[_particleCount];
        _weights = new double[_particleCount];

        _nextLength = new double[_particleCount];
        _nextMu = new double[_particleCount];
        _nextPenetration = new double[_particleCount];
        _logWeights = new double[_particleCount];
        _particleWaits = new double[_particleCount];
        _sortIndices = new int[_particleCount];

        InitializeParticles(baseMu, maxInitialQueue: 90.0);
    }

    /// <summary>
    /// Propagates the M_t/M_t/c particle ensemble, updates importance weights from multi-modal
    /// observations, computes posterior queue estimates & quantiles, and resamples when N_eff drops.
    /// </summary>
    public QueueEstimate Step(
        int observedQueueingUsers,
        double microStepRatePerMin,
        double rfDensity,
        int serverCount,
        double dtMinutes)
    {
        lock (_sync)
        {
            int obsUsers = Math.Max(0, observedQueueingUsers);
            double obsMicroRate = double.IsFinite(microStepRatePerMin) ? Math.Max(0.0, microStepRatePerMin) : 0.0;
            double obsRf = double.IsFinite(rfDensity) ? Math.Clamp(rfDensity, 0.01, 0.99) : 0.25;
            int servers = Math.Max(1, serverCount);
            double dt = double.IsFinite(dtMinutes) ? Math.Clamp(dtMinutes, 1e-4, 60.0) : 1.0 / 60.0;

            if (!_hasStepped)
            {
                _hasStepped = true;
                if (obsUsers > 15)
                {
                    double initialMeanMu = ComputeWeightedMean(_mu);
                    InitializeParticles(initialMeanMu, maxInitialQueue: Math.Max(90.0, obsUsers * 6.5));
                }
            }

            double sqrtDt = Math.Sqrt(dt);
            double sigmaMu = 0.10 * sqrtDt;
            double sigmaP = 0.035 * sqrtDt;
            double logObsUsersFact = LogFactorial(obsUsers);
            double maxLogWeight = double.NegativeInfinity;

            for (int i = 0; i < _particleCount; i++)
            {
                // 1. Random-walk parameter evolution (mu_t > 0, p_t in [0.05, 0.95]).
                double mu = Math.Clamp(_mu[i] + SampleNormal(0.0, sigmaMu), 0.15, 15.0);
                double p = Math.Clamp(_penetration[i] + SampleNormal(0.0, sigmaP), 0.05, 0.95);
                double len = _length[i];

                // 2. M_t/M_t/c queue propagation via Poisson arrivals & service departures.
                double arrivalRate = Math.Max(
                    0.05,
                    servers * mu * (0.45 + 1.15 * obsRf) * Math.Exp(SampleNormal(0.0, 0.20)));
                double departureRate = len > 0.0 ? Math.Min(len, servers) * mu : 0.0;

                int arrivals = SamplePoisson(arrivalRate * dt);
                int maxQueueInt = (int)Math.Clamp(Math.Round(len), 0.0, int.MaxValue);
                int departures = len > 0.0
                    ? Math.Min(maxQueueInt, SamplePoisson(departureRate * dt))
                    : 0;

                // Small birth-death exploration prevents particle collapse during rapid shockwaves.
                int explorePlus = SamplePoisson(0.50 * sqrtDt);
                int exploreMinus = SamplePoisson(0.50 * sqrtDt);
                len = Math.Max(0.0, len + arrivals - departures + explorePlus - exploreMinus);

                _length[i] = len;
                _mu[i] = mu;
                _penetration[i] = p;

                // 3. Multi-modal log-likelihood weights.
                int nQueue = (int)Math.Clamp(Math.Round(len), 0.0, int.MaxValue);
                double logLikUsers = ComputeUserObservationLogLikelihood(nQueue, obsUsers, p, logObsUsersFact);

                double expectedStepRate = Math.Min(len, servers) * mu;
                double sigmaStep = Math.Max(0.75, 0.45 * servers * mu);
                double diffStep = obsMicroRate - expectedStepRate;
                double logLikStep = -0.5 * (diffStep * diffStep) / (sigmaStep * sigmaStep);

                double expectedRf = 0.05 + 0.90 * (len / (len + 15.0));
                const double sigmaRf = 0.14;
                double diffRf = obsRf - expectedRf;
                double logLikRf = -0.5 * (diffRf * diffRf) / (sigmaRf * sigmaRf);

                double priorLogW = Math.Log(Math.Max(1e-300, _weights[i]));
                double lw = priorLogW + logLikUsers + logLikStep + logLikRf;
                if (!double.IsFinite(lw))
                {
                    lw = -1e6;
                }

                _logWeights[i] = lw;
                if (lw > maxLogWeight)
                {
                    maxLogWeight = lw;
                }
            }

            // 4. Normalize weights using log-sum-exp.
            double sumWeights = 0.0;
            for (int i = 0; i < _particleCount; i++)
            {
                double w = Math.Exp(_logWeights[i] - maxLogWeight);
                _weights[i] = w;
                sumWeights += w;
            }

            if (!double.IsFinite(sumWeights) || sumWeights <= 0.0)
            {
                double uniform = 1.0 / _particleCount;
                for (int i = 0; i < _particleCount; i++)
                {
                    _weights[i] = uniform;
                }
            }
            else
            {
                double invSum = 1.0 / sumWeights;
                for (int i = 0; i < _particleCount; i++)
                {
                    _weights[i] *= invSum;
                }
            }

            // 5. Posterior summary statistics & weighted quantiles.
            double meanLength = 0.0;
            double meanMu = 0.0;
            double sumSqWeights = 0.0;

            for (int i = 0; i < _particleCount; i++)
            {
                double w = _weights[i];
                meanLength += w * _length[i];
                meanMu += w * _mu[i];
                sumSqWeights += w * w;

                _particleWaits[i] = _length[i] / Math.Max(0.1, servers * _mu[i]);
                _sortIndices[i] = i;
            }

            double waitMinutes = meanLength / Math.Max(0.1, servers * meanMu);
            Array.Sort(_sortIndices, (a, b) => _particleWaits[a].CompareTo(_particleWaits[b]));

            double waitP10 = ComputeSortedWeightedQuantile(0.10);
            double waitP90 = ComputeSortedWeightedQuantile(0.90);
            waitP10 = Math.Min(waitP10, waitMinutes);
            waitP90 = Math.Max(waitP90, waitMinutes);

            double nEff = 1.0 / Math.Max(1e-12, sumSqWeights);
            double spreadRatio = (waitP90 - waitP10) / Math.Max(0.5, waitMinutes);
            double spreadFactor = 1.0 / (1.0 + 0.5 * spreadRatio);
            double effFactor = Math.Clamp(nEff / _particleCount, 0.0, 1.0);
            double confidence = Math.Clamp(0.30 + 0.45 * spreadFactor + 0.25 * effFactor, 0.05, 0.99);

            // 6. Systematic resampling when effective sample size falls below N / 2.
            if (nEff < _particleCount / 2.0)
            {
                SystematicResample();
            }

            return new QueueEstimate(
                QueueLength: Math.Round(meanLength, 2),
                WaitMinutes: Math.Round(waitMinutes, 2),
                WaitP10: Math.Round(waitP10, 2),
                WaitP90: Math.Round(waitP90, 2),
                ServiceRatePerMin: Math.Round(meanMu, 3),
                Confidence: Math.Round(confidence, 3));
        }
    }

    private void InitializeParticles(double baseMu, double maxInitialQueue)
    {
        // Stratified queue lengths shuffled independently from penetration to span the joint prior.
        var shuffledOrder = new int[_particleCount];
        for (int i = 0; i < _particleCount; i++)
        {
            shuffledOrder[i] = i;
        }

        for (int i = _particleCount - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (shuffledOrder[i], shuffledOrder[j]) = (shuffledOrder[j], shuffledOrder[i]);
        }

        double uniformWeight = 1.0 / _particleCount;
        for (int i = 0; i < _particleCount; i++)
        {
            double lStrat = (shuffledOrder[i] + _rng.NextDouble()) / _particleCount;
            double pStrat = (i + _rng.NextDouble()) / _particleCount;

            _length[i] = Math.Floor(lStrat * maxInitialQueue);
            _penetration[i] = Math.Clamp(0.10 + pStrat * 0.78, 0.05, 0.95);
            _mu[i] = Math.Clamp(baseMu + SampleNormal(0.0, 0.35 * baseMu), 0.20, 15.0);
            _weights[i] = uniformWeight;
        }
    }

    private double ComputeWeightedMean(double[] values)
    {
        double sum = 0.0;
        for (int i = 0; i < _particleCount; i++)
        {
            sum += _weights[i] * values[i];
        }

        return sum;
    }

    private double ComputeSortedWeightedQuantile(double q)
    {
        double cumWeight = 0.0;
        double prevCumWeight = 0.0;
        double prevVal = _particleWaits[_sortIndices[0]];

        for (int k = 0; k < _particleCount; k++)
        {
            int idx = _sortIndices[k];
            double w = _weights[idx];
            double val = _particleWaits[idx];
            cumWeight += w;

            if (cumWeight >= q)
            {
                if (k == 0 || cumWeight <= prevCumWeight + 1e-12)
                {
                    return val;
                }

                double alpha = (q - prevCumWeight) / (cumWeight - prevCumWeight);
                return prevVal + Math.Clamp(alpha, 0.0, 1.0) * (val - prevVal);
            }

            prevCumWeight = cumWeight;
            prevVal = val;
        }

        return _particleWaits[_sortIndices[_particleCount - 1]];
    }

    private void SystematicResample()
    {
        double step = 1.0 / _particleCount;
        double u0 = _rng.NextDouble() * step;
        double cumWeight = _weights[0];
        int j = 0;

        for (int i = 0; i < _particleCount; i++)
        {
            double u = u0 + i * step;
            while (u > cumWeight && j < _particleCount - 1)
            {
                j++;
                cumWeight += _weights[j];
            }

            _nextLength[i] = _length[j];
            _nextMu[i] = _mu[j];
            _nextPenetration[i] = _penetration[j];
        }

        double uniformWeight = 1.0 / _particleCount;
        for (int i = 0; i < _particleCount; i++)
        {
            // Light post-resampling roughening preserves diversity across continuous/integer states.
            double jitterL = _rng.NextDouble() < 0.15 ? (_rng.Next(3) - 1) : 0.0;
            _length[i] = Math.Max(0.0, _nextLength[i] + jitterL);
            _mu[i] = Math.Clamp(_nextMu[i] + SampleNormal(0.0, 0.025), 0.15, 15.0);
            _penetration[i] = Math.Clamp(_nextPenetration[i] + SampleNormal(0.0, 0.012), 0.05, 0.95);
            _weights[i] = uniformWeight;
        }
    }

    private double SampleNormal(double mean, double stdDev)
    {
        double u1 = Math.Max(1e-12, 1.0 - _rng.NextDouble());
        double u2 = _rng.NextDouble();
        double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        return mean + stdDev * z;
    }

    private int SamplePoisson(double lambda)
    {
        if (lambda <= 0.0 || !double.IsFinite(lambda))
        {
            return 0;
        }

        if (lambda < 30.0)
        {
            double threshold = Math.Exp(-lambda);
            int k = 0;
            double p = 1.0;
            do
            {
                k++;
                p *= _rng.NextDouble();
            } while (p > threshold);

            return k - 1;
        }

        return (int)Math.Clamp(Math.Round(SampleNormal(lambda, Math.Sqrt(lambda))), 0.0, int.MaxValue);
    }

    public static double ComputeUserObservationLogLikelihood(int nQueue, int obsUsers, double p)
    {
        int cleanQueue = Math.Max(0, nQueue);
        int cleanObs = Math.Max(0, obsUsers);
        double safeP = double.IsFinite(p) ? Math.Clamp(p, 1e-6, 1.0 - 1e-6) : 0.22;
        return ComputeUserObservationLogLikelihood(cleanQueue, cleanObs, safeP, LogFactorial(cleanObs));
    }

    private static double ComputeUserObservationLogLikelihood(int nQueue, int obsUsers, double p, double logObsUsersFact)
    {
        if (nQueue >= obsUsers)
        {
            if (nQueue == 0)
            {
                return 0.0;
            }

            return LogFactorial(nQueue) - logObsUsersFact - LogFactorial(nQueue - obsUsers)
                   + obsUsers * Math.Log(p)
                   + (nQueue - obsUsers) * Math.Log(1.0 - p);
        }

        // Continuous monotonic penalty strictly below the nQueue == obsUsers Binomial boundary.
        return obsUsers * Math.Log(p) - 2.0 * (obsUsers - nQueue);
    }

    private static double LogFactorial(int n)
    {
        if (n <= 1)
        {
            return 0.0;
        }

        if (n < MaxFactorialTable)
        {
            return LogFactorials[n];
        }

        return n * Math.Log(n) - n + 0.5 * Math.Log(2.0 * Math.PI * n);
    }

    private static double[] BuildLogFactorials()
    {
        var table = new double[MaxFactorialTable];
        table[0] = 0.0;
        for (int i = 1; i < MaxFactorialTable; i++)
        {
            table[i] = table[i - 1] + Math.Log(i);
        }

        return table;
    }
}
