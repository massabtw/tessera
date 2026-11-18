using Tessera.Api.Domain;

namespace Tessera.Api.MathEngine;

/// <summary>
/// Spatio-Temporal Graph Engine over the 37-hex Curitiba lattice using Chebyshev polynomials
/// of the scaled normalized Laplacian and Recursive Least Squares (RLS) adaptive horizon weights.
/// </summary>
public sealed class SpatioTemporalGraphEngine
{
    private const double ForgettingFactor = 0.985;
    private const int HorizonCount = 3;
    private const int FeatureCount = 3;

    private readonly object _sync = new();
    private readonly int _nodeCount;
    private readonly string[] _hexIds;
    private readonly Dictionary<string, int> _hexIndex;

    private readonly double[,] _lNorm;
    private readonly double[,] _lTilde;
    private readonly double[,] _t0;
    private readonly double[,] _t1;
    private readonly double[,] _t2;

    // RLS state per forecast horizon: +5m (0), +10m (1), +15m (2).
    private readonly double[][] _weights;
    private readonly double[][,] _covariances;
    private readonly Queue<double[,]> _featureHistory = new();

    private readonly double[] _lastPressures;
    private readonly Dictionary<string, double[]> _lastForecasts;

    public SpatioTemporalGraphEngine()
        : this(GeoHexGrid.GenerateCityGrid())
    {
    }

    public SpatioTemporalGraphEngine(IReadOnlyList<HexCellStateDto> hexCells)
    {
        IReadOnlyList<HexCellStateDto> cells = hexCells is { Count: > 0 }
            ? hexCells
            : GeoHexGrid.GenerateCityGrid();

        _nodeCount = cells.Count;
        _hexIds = new string[_nodeCount];
        _hexIndex = new Dictionary<string, int>(_nodeCount, StringComparer.Ordinal);

        for (int i = 0; i < _nodeCount; i++)
        {
            string hexId = cells[i].HexId;
            _hexIds[i] = hexId;
            _hexIndex[hexId] = i;
        }

        // Build symmetric adjacency matrix A from GeoHexGrid.GetNeighbors.
        var adjacency = new double[_nodeCount, _nodeCount];
        var degrees = new double[_nodeCount];

        for (int i = 0; i < _nodeCount; i++)
        {
            IReadOnlyList<string> neighbors = GeoHexGrid.GetNeighbors(_hexIds[i]);
            foreach (string neighborId in neighbors)
            {
                if (_hexIndex.TryGetValue(neighborId, out int j) && i != j)
                {
                    adjacency[i, j] = 1.0;
                    adjacency[j, i] = 1.0;
                }
            }
        }

        var invSqrtDeg = new double[_nodeCount];
        for (int i = 0; i < _nodeCount; i++)
        {
            double deg = 0.0;
            for (int j = 0; j < _nodeCount; j++)
            {
                deg += adjacency[i, j];
            }

            degrees[i] = deg;
            invSqrtDeg[i] = deg > 0.0 ? 1.0 / Math.Sqrt(deg) : 0.0;
        }

        // L_norm = I - D^{-1/2} A D^{-1/2}, L_tilde = L_norm - I.
        _lNorm = new double[_nodeCount, _nodeCount];
        _lTilde = new double[_nodeCount, _nodeCount];
        _t0 = new double[_nodeCount, _nodeCount];
        _t1 = new double[_nodeCount, _nodeCount];
        _t2 = new double[_nodeCount, _nodeCount];

        for (int i = 0; i < _nodeCount; i++)
        {
            for (int j = 0; j < _nodeCount; j++)
            {
                double identity = i == j ? 1.0 : 0.0;
                double normAdj = adjacency[i, j] * invSqrtDeg[i] * invSqrtDeg[j];
                _lNorm[i, j] = identity - normAdj;
                _lTilde[i, j] = _lNorm[i, j] - identity;
                _t0[i, j] = identity;
                _t1[i, j] = _lTilde[i, j];
            }
        }

        // T_2(L_tilde) = 2 * L_tilde^2 - I.
        for (int i = 0; i < _nodeCount; i++)
        {
            for (int j = 0; j < _nodeCount; j++)
            {
                double sq = 0.0;
                for (int k = 0; k < _nodeCount; k++)
                {
                    sq += _lTilde[i, k] * _lTilde[k, j];
                }

                double identity = i == j ? 1.0 : 0.0;
                _t2[i, j] = 2.0 * sq - identity;
            }
        }

        // Initialize 3-weight vectors for +5m, +10m, +15m with physically stable diffusion priors.
        _weights = new[]
        {
            new[] { 0.82, -0.15, 0.03 },
            new[] { 0.70, -0.24, 0.06 },
            new[] { 0.60, -0.28, 0.12 }
        };

        _covariances = new double[HorizonCount][,];
        for (int h = 0; h < HorizonCount; h++)
        {
            _covariances[h] = new double[FeatureCount, FeatureCount];
            for (int r = 0; r < FeatureCount; r++)
            {
                _covariances[h][r, r] = 0.5;
            }
        }

        _lastPressures = new double[_nodeCount];
        _lastForecasts = new Dictionary<string, double[]>(_nodeCount, StringComparer.Ordinal);
        for (int i = 0; i < _nodeCount; i++)
        {
            _lastForecasts[_hexIds[i]] = new[] { 0.0, 0.0, 0.0 };
        }
    }

    /// <summary>
    /// Computes Chebyshev 0/1/2-hop spatial features, updates RLS weights for +5/+10/+15 min horizons,
    /// and forecasts future pressures for each hex cell.
    /// </summary>
    public Dictionary<string, double[]> StepAndForecast(IReadOnlyDictionary<string, double> currentHexPressures)
    {
        lock (_sync)
        {
            var x = new double[_nodeCount];
            if (currentHexPressures != null)
            {
                for (int i = 0; i < _nodeCount; i++)
                {
                    if (currentHexPressures.TryGetValue(_hexIds[i], out double val) && double.IsFinite(val))
                    {
                        x[i] = Math.Max(0.0, val);
                    }
                }
            }

            // Compute Phi[i, 0..2] = [ (T_0 x)_i, (T_1 x)_i, (T_2 x)_i ].
            var phi = new double[_nodeCount, FeatureCount];
            for (int i = 0; i < _nodeCount; i++)
            {
                double f0 = 0.0;
                double f1 = 0.0;
                double f2 = 0.0;
                for (int j = 0; j < _nodeCount; j++)
                {
                    double xj = x[j];
                    f0 += _t0[i, j] * xj;
                    f1 += _t1[i, j] * xj;
                    f2 += _t2[i, j] * xj;
                }

                phi[i, 0] = f0;
                phi[i, 1] = f1;
                phi[i, 2] = f2;
            }

            // Train RLS weights using lagged feature matrices from previous ticks.
            if (_featureHistory.Count > 0)
            {
                double[][,] laggedSnapshots = _featureHistory.ToArray();
                for (int h = 0; h < HorizonCount; h++)
                {
                    int lagIdx = laggedSnapshots.Length - 1 - h;
                    if (lagIdx >= 0)
                    {
                        UpdateRlsHorizon(h, laggedSnapshots[lagIdx], x);
                    }
                }
            }

            _featureHistory.Enqueue(phi);
            while (_featureHistory.Count > HorizonCount)
            {
                _featureHistory.Dequeue();
            }

            var output = new Dictionary<string, double[]>(_nodeCount, StringComparer.Ordinal);
            for (int i = 0; i < _nodeCount; i++)
            {
                _lastPressures[i] = x[i];
                var forecast = new double[HorizonCount];
                for (int h = 0; h < HorizonCount; h++)
                {
                    double raw = _weights[h][0] * phi[i, 0]
                               + _weights[h][1] * phi[i, 1]
                               + _weights[h][2] * phi[i, 2];

                    forecast[h] = double.IsFinite(raw) ? Math.Max(0.0, raw) : x[i];
                }

                _lastForecasts[_hexIds[i]] = forecast;
                output[_hexIds[i]] = new[] { forecast[0], forecast[1], forecast[2] };
            }

            return output;
        }
    }

    /// <summary>
    /// Forecasts +5, +10, +15 min wait times (minutes) for a POI inside <paramref name="hexId"/>
    /// combining current wait time, local arrival pressure, and the graph-propagated hex trend.
    /// </summary>
    public double[] ForecastPoi(string hexId, double currentWaitMinutes, double arrivalPressure)
    {
        lock (_sync)
        {
            double cleanWait = double.IsFinite(currentWaitMinutes) ? Math.Max(0.0, currentWaitMinutes) : 0.0;
            double cleanArrival = double.IsFinite(arrivalPressure) ? Math.Max(0.0, arrivalPressure) : 0.0;

            var result = new double[HorizonCount];

            if (!string.IsNullOrWhiteSpace(hexId)
                && _hexIndex.TryGetValue(hexId, out int idx)
                && _lastForecasts.TryGetValue(hexId, out double[]? hexForecast))
            {
                double hexNow = _lastPressures[idx];
                double basePressure = Math.Max(0.05, hexNow);

                for (int h = 0; h < HorizonCount; h++)
                {
                    double ratio = hexNow > 0.02
                        ? Math.Clamp(hexForecast[h] / basePressure, 0.55, 2.25)
                        : 1.0;

                    double excessArrival = Math.Max(0.0, cleanArrival - hexNow);
                    double arrivalPush = excessArrival * (0.9 + 0.5 * h);
                    double zeroWaitWeight = Math.Clamp(1.0 - cleanWait / 0.25, 0.0, 1.0);
                    double baselineFromGraph = zeroWaitWeight * hexForecast[h] * (1.2 + 0.4 * h);

                    double predicted = cleanWait * ratio + arrivalPush + baselineFromGraph;
                    result[h] = Math.Round(Math.Clamp(predicted, 0.0, 120.0), 2);
                }

                return result;
            }

            for (int h = 0; h < HorizonCount; h++)
            {
                double drift = cleanArrival * (0.6 + 0.4 * h);
                result[h] = Math.Round(Math.Clamp(cleanWait + drift, 0.0, 120.0), 2);
            }

            return result;
        }
    }

    private void UpdateRlsHorizon(int horizon, double[,] laggedPhi, double[] targets)
    {
        double[] w = _weights[horizon];
        double[,] p = _covariances[horizon];
        double perNodeLambda = Math.Pow(ForgettingFactor, 1.0 / Math.Max(1, _nodeCount));
        double invLambda = 1.0 / perNodeLambda;

        var phiVec = new double[FeatureCount];
        var pPhi = new double[FeatureCount];
        var gain = new double[FeatureCount];

        for (int i = 0; i < _nodeCount; i++)
        {
            double normSq = 0.0;
            for (int r = 0; r < FeatureCount; r++)
            {
                double val = laggedPhi[i, r];
                phiVec[r] = val;
                normSq += val * val;
            }

            // Skip uninformative zero feature vectors to avoid covariance windup.
            if (normSq < 1e-10)
            {
                continue;
            }

            double pred = w[0] * phiVec[0] + w[1] * phiVec[1] + w[2] * phiVec[2];
            double error = targets[i] - pred;

            double quad = 0.0;
            for (int r = 0; r < FeatureCount; r++)
            {
                double sum = 0.0;
                for (int c = 0; c < FeatureCount; c++)
                {
                    sum += p[r, c] * phiVec[c];
                }

                pPhi[r] = sum;
                quad += phiVec[r] * sum;
            }

            double denom = perNodeLambda + quad;
            if (denom <= 1e-12)
            {
                continue;
            }

            for (int r = 0; r < FeatureCount; r++)
            {
                gain[r] = pPhi[r] / denom;
                double updated = w[r] + gain[r] * error;
                if (double.IsFinite(updated))
                {
                    w[r] = Math.Clamp(updated, -2.0, 2.0);
                }
            }

            double maxDiag = 0.0;
            for (int r = 0; r < FeatureCount; r++)
            {
                for (int c = 0; c < FeatureCount; c++)
                {
                    double nextP = (p[r, c] - gain[r] * pPhi[c]) * invLambda;
                    p[r, c] = double.IsFinite(nextP) ? nextP : (r == c ? 0.5 : 0.0);
                }
            }

            // Enforce symmetry, positive diagonal floor, and windup cap.
            for (int r = 0; r < FeatureCount; r++)
            {
                for (int c = r + 1; c < FeatureCount; c++)
                {
                    double avg = 0.5 * (p[r, c] + p[c, r]);
                    p[r, c] = avg;
                    p[c, r] = avg;
                }

                p[r, r] = Math.Max(1e-5, p[r, r]);
                if (p[r, r] > maxDiag)
                {
                    maxDiag = p[r, r];
                }
            }

            if (maxDiag > 25.0)
            {
                double scale = 25.0 / maxDiag;
                for (int r = 0; r < FeatureCount; r++)
                {
                    for (int c = 0; c < FeatureCount; c++)
                    {
                        p[r, c] *= scale;
                    }
                }
            }
        }
    }
}
