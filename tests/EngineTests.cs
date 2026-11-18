using System.Numerics;
using Tessera.Api.Crypto;
using Tessera.Api.Domain;
using Tessera.Api.MathEngine;
using Tessera.Api.SignalProcessing;
using Xunit;

namespace Tessera.Tests;

public class EngineTests
{
    [Fact]
    public void SchnorrNizk_ValidProofAccepted_AndTamperedProofRejected()
    {
        var generator = P256Curve.GetGenerator();
        Assert.False(generator.IsInfinity);
        Assert.True(P256Curve.IsOnCurve(generator.X, generator.Y));

        BigInteger secretKey = BigInteger.Parse("7123456789012345678901234567890123456789012345678901");
        Assert.True(secretKey > BigInteger.Zero && secretKey < P256Curve.N);

        string hexId = GeoHexGrid.LatLonToHexId(-25.4284, -49.2733);
        long epochBucket = 173190000L;
        double noisyLat = -25.428512;
        double noisyLon = -49.273198;

        string canonicalPayload = SchnorrNizkVerifier.BuildCanonicalPayload(
            hexId,
            noisyLat,
            noisyLon,
            KinematicState.Queueing,
            epochBucket);

        SchnorrProofDto proof = SchnorrNizkVerifier.GenerateProof(
            secretKey,
            canonicalPayload,
            hexId,
            epochBucket);

        Assert.True(SchnorrNizkVerifier.VerifyProof(proof, canonicalPayload));

        char replacementChar = proof.ResponseZHex[0] == 'a' ? 'b' : 'a';
        string tamperedResponse = replacementChar + proof.ResponseZHex[1..];
        SchnorrProofDto tamperedProof = proof with { ResponseZHex = tamperedResponse };
        Assert.False(SchnorrNizkVerifier.VerifyProof(tamperedProof, canonicalPayload));

        string tamperedPayload = SchnorrNizkVerifier.BuildCanonicalPayload(
            hexId,
            noisyLat + 0.0025,
            noisyLon,
            KinematicState.Queueing,
            epochBucket);
        Assert.False(SchnorrNizkVerifier.VerifyProof(proof, tamperedPayload));
    }

    [Fact]
    public void PlanarLaplace_RespectsNonZeroPerturbationAndStatisticalRadius()
    {
        const double originLat = -25.4284;
        const double originLon = -49.2733;
        const double epsilon = 0.025;
        const int sampleCount = 250;

        double radiusSum = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            var (noisyLat, noisyLon, radiusMeters) = GeoIndistinguishability.ApplyPlanarLaplace(
                originLat,
                originLon,
                epsilon);

            Assert.True(double.IsFinite(noisyLat));
            Assert.True(double.IsFinite(noisyLon));
            Assert.True(double.IsFinite(radiusMeters));
            Assert.True(radiusMeters > 0.0);
            Assert.True(noisyLat != originLat || noisyLon != originLon);

            radiusSum += radiusMeters;
        }

        double empiricalMeanRadius = radiusSum / sampleCount;
        // Theoretical E[r] = 2 / epsilon = 80m; check generous non-flaky bounds around 80m.
        Assert.InRange(empiricalMeanRadius, 50.0, 115.0);
    }

    [Fact]
    public void Radix2Fft_IsolatesStepBandVsChassisBand()
    {
        const double sampleRateHz = 16.0;
        var walkingWave = new double[64];
        var chassisWave = new double[64];

        for (int n = 0; n < 64; n++)
        {
            double t = n / sampleRateHz;
            walkingWave[n] = 9.81 + 2.2 * Math.Sin(2.0 * Math.PI * 1.5 * t);
            chassisWave[n] = 9.81 + 1.8 * Math.Sin(2.0 * Math.PI * 5.5 * t);
        }

        GaitFeatures walkFeatures = Radix2Fft.ExtractFeatures(walkingWave, ComputeVariance(walkingWave));
        Assert.Equal(32, walkFeatures.Spectrum32.Length);
        Assert.True(walkFeatures.StepBandEnergy > walkFeatures.ChassisBandEnergy);
        Assert.True(walkFeatures.StepBandEnergy > 0.5);

        GaitFeatures chassisFeatures = Radix2Fft.ExtractFeatures(chassisWave, ComputeVariance(chassisWave));
        Assert.Equal(32, chassisFeatures.Spectrum32.Length);
        Assert.True(chassisFeatures.ChassisBandEnergy > chassisFeatures.StepBandEnergy);
        Assert.True(chassisFeatures.ChassisBandEnergy > 0.4);
    }

    [Fact]
    public void KinematicHmmClassifier_ClassifiesQueueingVsWalkingAcrossSequence()
    {
        const double sampleRateHz = 16.0;
        var queueingWave = new double[64];
        var walkingWave = new double[64];

        for (int n = 0; n < 64; n++)
        {
            double t = n / sampleRateHz;
            queueingWave[n] = 9.81
                + 0.07 * Math.Sin(2.0 * Math.PI * 0.35 * t)
                + (((n / 8) % 2 == 0)
                    ? 0.42 * Math.Sin(2.0 * Math.PI * 1.0 * t)
                    : 0.02 * Math.Sin(2.0 * Math.PI * 0.8 * t));

            walkingWave[n] = 9.81
                + 1.9 * Math.Sin(2.0 * Math.PI * 1.5 * t)
                + 0.35 * Math.Sin(2.0 * Math.PI * 3.0 * t);
        }

        double queueVar = ComputeVariance(queueingWave);
        double walkVar = ComputeVariance(walkingWave);

        GaitFeatures queueFeatures = Radix2Fft.ExtractFeatures(queueingWave, queueVar);
        GaitFeatures walkFeatures = Radix2Fft.ExtractFeatures(walkingWave, walkVar);

        var hmm = new KinematicHmmClassifier();
        KinematicState queueState = KinematicState.Idle;
        for (int step = 0; step < 6; step++)
        {
            queueState = hmm.Update(queueFeatures, queueVar);
        }

        Assert.Equal(KinematicState.Queueing, queueState);

        KinematicState walkState = KinematicState.Idle;
        for (int step = 0; step < 6; step++)
        {
            walkState = hmm.Update(walkFeatures, walkVar);
        }

        Assert.Equal(KinematicState.Walking, walkState);
    }

    [Fact]
    public void QueueParticleFilter_ConvergesWithValidQuantiles()
    {
        var filter = new QueueParticleFilter(particleCount: 250, initialServiceRatePerMin: 1.8);
        QueueEstimate? latest = null;

        for (int step = 0; step < 20; step++)
        {
            latest = filter.Step(
                observedQueueingUsers: 12,
                microStepRatePerMin: 2.4,
                rfDensity: 0.72,
                serverCount: 3,
                dtMinutes: 0.5);
        }

        Assert.NotNull(latest);
        Assert.True(double.IsFinite(latest.QueueLength) && latest.QueueLength > 0.0);
        Assert.True(double.IsFinite(latest.WaitMinutes) && latest.WaitMinutes > 0.0);
        Assert.True(double.IsFinite(latest.WaitP10) && latest.WaitP10 >= 0.0);
        Assert.True(double.IsFinite(latest.WaitP90) && latest.WaitP90 >= latest.WaitMinutes);
        Assert.True(latest.WaitP10 <= latest.WaitMinutes);
        Assert.True(latest.WaitMinutes <= latest.WaitP90);
        Assert.True(latest.ServiceRatePerMin > 0.0);
        Assert.InRange(latest.Confidence, 0.0, 1.0);
    }

    [Fact]
    public void SpatioTemporalGraphEngine_ProducesThreeHorizonForecasts()
    {
        List<HexCellStateDto> grid = GeoHexGrid.GenerateCityGrid();
        Assert.Equal(37, grid.Count);

        string centerHex = GeoHexGrid.LatLonToHexId(-25.4284, -49.2733);
        var neighborSet = GeoHexGrid.GetNeighbors(centerHex).ToHashSet();

        var pressures = new Dictionary<string, double>(grid.Count);
        foreach (HexCellStateDto cell in grid)
        {
            if (cell.HexId == centerHex)
            {
                pressures[cell.HexId] = 0.85;
            }
            else if (neighborSet.Contains(cell.HexId))
            {
                pressures[cell.HexId] = 0.55;
            }
            else
            {
                pressures[cell.HexId] = 0.20;
            }
        }

        var engine = new SpatioTemporalGraphEngine();
        Dictionary<string, double[]> forecasts = new();
        for (int step = 0; step < 5; step++)
        {
            forecasts = engine.StepAndForecast(pressures);
        }

        Assert.Equal(37, forecasts.Count);
        foreach (HexCellStateDto cell in grid)
        {
            Assert.True(forecasts.TryGetValue(cell.HexId, out double[]? horizons));
            Assert.NotNull(horizons);
            Assert.Equal(3, horizons.Length);
            Assert.All(horizons, v => Assert.True(double.IsFinite(v) && v >= 0.0));
        }
    }

    private static double ComputeVariance(double[] values)
    {
        double mean = values.Average();
        double sumSq = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            double diff = values[i] - mean;
            sumSq += diff * diff;
        }

        return sumSq / values.Length;
    }
}
