using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Tessera.Api.Crypto;
using Tessera.Api.Domain;
using Tessera.Api.MathEngine;
using Tessera.Api.SignalProcessing;

namespace Tessera.Api.Actors;

public record TelemetryProcessResult(
    bool Accepted,
    string Reason,
    string? NullifierHash,
    KinematicState ServerClassifiedState,
    GaitFeatures? Features);

/// <summary>
/// Thread-safe in-memory actor mesh orchestrating 37 hex actors, POI particle filters,
/// transit vehicle Kalman inverters, per-sensor kinematic HMMs, epoch replay sets,
/// shockwave modifiers, and spatio-temporal graph forecasting.
/// </summary>
public sealed class UrbanMeshActorSystem
{
    public const double EpsilonBudget = 0.025;
    public const long EpochBucketSeconds = 60;
    private const long MaxPastEpochBuckets = 5;
    private const long MaxFutureEpochBuckets = 1;
    private const int MaxEpochRetentionBuckets = 64;
    private const int DefaultMaxSensorActors = 8192;
    private const double EarthRadiusMeters = 6371000.0;
    private const double DegToRad = Math.PI / 180.0;

    private readonly ConcurrentDictionary<string, HexActor> _hexActors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PoiActor> _poiActors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, VehicleActor> _vehicleActors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SensorActor> _sensorActors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, byte>> _epochNullifiers = new();

    private readonly SpatioTemporalGraphEngine _graphEngine;
    private readonly Func<long> _utcEpochProvider;
    private readonly int _maxSensorActors;
    private readonly ReaderWriterLockSlim _stateLock = new(LockRecursionPolicy.NoRecursion);
    private readonly object _epochReplayLock = new();
    private readonly object _auditLock = new();
    private int _pruningSensors;

    private long _verifiedProofsCount;
    private long _rejectedSybilCount;
    private long _verificationSamples;
    private double _avgVerificationMs;

    [ActivatorUtilitiesConstructor]
    public UrbanMeshActorSystem()
        : this(null, DefaultMaxSensorActors)
    {
    }

    public UrbanMeshActorSystem(Func<long>? utcEpochProvider, int maxSensorActors = DefaultMaxSensorActors)
    {
        _utcEpochProvider = utcEpochProvider ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / EpochBucketSeconds);
        _maxSensorActors = Math.Max(8, maxSensorActors);
        List<HexCellStateDto> grid = GeoHexGrid.GenerateCityGrid();
        foreach (HexCellStateDto cell in grid)
        {
            _hexActors[cell.HexId] = new HexActor(cell);
        }

        _graphEngine = new SpatioTemporalGraphEngine(grid);
    }

    public void SeedInfrastructure(IEnumerable<PoiStateDto> pois, IEnumerable<TransitVehicleStateDto> vehicles)
    {
        _stateLock.EnterWriteLock();
        try
        {
            _poiActors.Clear();
            _vehicleActors.Clear();

        if (pois != null)
        {
            foreach (PoiStateDto rawPoi in pois)
            {
                if (rawPoi == null || string.IsNullOrWhiteSpace(rawPoi.Id))
                {
                    continue;
                }

                string resolvedHexId = !string.IsNullOrWhiteSpace(rawPoi.HexId) && _hexActors.ContainsKey(rawPoi.HexId)
                    ? rawPoi.HexId
                    : GeoHexGrid.LatLonToHexId(rawPoi.Lat, rawPoi.Lon);

                QueueEstimate initialEst = rawPoi.CurrentEstimate ?? new QueueEstimate(0.0, 0.0, 0.0, 0.0, 1.8, 0.5);
                double[] initialForecast = rawPoi.ForecastPlus5_10_15Min is { Length: 3 }
                    ? new[] { rawPoi.ForecastPlus5_10_15Min[0], rawPoi.ForecastPlus5_10_15Min[1], rawPoi.ForecastPlus5_10_15Min[2] }
                    : new[] { initialEst.WaitMinutes, initialEst.WaitMinutes, initialEst.WaitMinutes };

                int servers = Math.Max(1, rawPoi.ServerCount);
                double cleanRf = double.IsFinite(rawPoi.RfDensity) && rawPoi.RfDensity > 0.0
                    ? Math.Clamp(rawPoi.RfDensity, 0.02, 0.98)
                    : 0.25;

                PoiStateDto normalizedPoi = rawPoi with
                {
                    HexId = resolvedHexId,
                    ServerCount = servers,
                    CurrentEstimate = initialEst,
                    RfDensity = cleanRf,
                    ForecastPlus5_10_15Min = initialForecast
                };

                _poiActors[normalizedPoi.Id] = new PoiActor(normalizedPoi);
            }
        }

        if (vehicles != null)
        {
            foreach (TransitVehicleStateDto rawVehicle in vehicles)
            {
                if (rawVehicle == null || string.IsNullOrWhiteSpace(rawVehicle.VehicleId))
                {
                    continue;
                }

                int cap = rawVehicle.Capacity > 0 ? rawVehicle.Capacity : 160;
                double occ = double.IsFinite(rawVehicle.OccupancyPercent)
                    ? Math.Clamp(rawVehicle.OccupancyPercent, 0.0, 130.0)
                    : 20.0;
                int pax = rawVehicle.EstimatedPassengers >= 0 ? rawVehicle.EstimatedPassengers : (int)Math.Round(cap * occ / 100.0);

                TransitVehicleStateDto normalizedVehicle = rawVehicle with
                {
                    Capacity = cap,
                    OccupancyPercent = occ,
                    EstimatedPassengers = pax,
                    LastDwellSeconds = Math.Max(0.0, rawVehicle.LastDwellSeconds)
                };

                _vehicleActors[normalizedVehicle.VehicleId] = new VehicleActor(normalizedVehicle);
            }
        }

        // Warm up initial hex pressures and graph forecasts from seeded POIs.
        var initialPressures = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        foreach (string hexId in _hexActors.Keys)
        {
            initialPressures[hexId] = 0.05;
        }

        foreach (PoiActor poiActor in _poiActors.Values)
        {
            lock (poiActor.Sync)
            {
                double waitPart = poiActor.State.CurrentEstimate.WaitMinutes / 7.0;
                double queuePart = poiActor.State.CurrentEstimate.QueueLength / 42.0;
                double waitContribution = Math.Clamp(0.50 * waitPart + 0.50 * queuePart + 0.20 * poiActor.State.RfDensity, 0.05, 1.35);
                string hId = poiActor.State.HexId;
                if (initialPressures.TryGetValue(hId, out double existing))
                {
                    initialPressures[hId] = Math.Max(existing, waitContribution);
                }
            }
        }

        Dictionary<string, double[]> initialForecasts = _graphEngine.StepAndForecast(initialPressures);
        foreach (KeyValuePair<string, HexActor> kvp in _hexActors)
        {
            double pressure = initialPressures.GetValueOrDefault(kvp.Key, 0.05);
            double f15 = initialForecasts.TryGetValue(kvp.Key, out double[]? fc) ? fc[2] : pressure;
            lock (kvp.Value.Sync)
            {
                kvp.Value.State = kvp.Value.State with
                {
                    QueuePressure = Math.Round(pressure, 3),
                    RfShadowDensity = 0.15,
                    TransitDelayFactor = Math.Round(0.15 * pressure, 3),
                    ForecastPressure15m = Math.Round(f15, 3)
                };
            }
        }
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    public bool PoiExists(string? poiId)
    {
        if (string.IsNullOrWhiteSpace(poiId))
        {
            return false;
        }

        _stateLock.EnterReadLock();
        try
        {
            return _poiActors.ContainsKey(poiId.Trim());
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    public TelemetryProcessResult ProcessTelemetry(
        TelemetryPacketDto packet,
        Func<string, long, string, bool>? persistentNullifierRecorder = null)
    {
        if (packet == null
            || string.IsNullOrWhiteSpace(packet.HexId)
            || !_hexActors.ContainsKey(packet.HexId)
            || packet.Proof == null
            || packet.Proof.PublicKey == null
            || packet.Proof.CommitmentR == null
            || !P256Curve.IsCanonicalHex64(packet.Proof.NullifierHash)
            || !double.IsFinite(packet.NoisyLat)
            || packet.NoisyLat < -90.0
            || packet.NoisyLat > 90.0
            || !double.IsFinite(packet.NoisyLon)
            || packet.NoisyLon < -180.0
            || packet.NoisyLon > 180.0
            || !Enum.IsDefined(packet.ClientClassifiedState)
            || (packet.AccelMagnitude64 != null && packet.AccelMagnitude64.Length > 256)
            || (packet.RssiSamplesDbm != null && packet.RssiSamplesDbm.Length > 256)
            || (!string.IsNullOrWhiteSpace(packet.TargetPoiId) &&
                (packet.TargetPoiId.Contains('|') || (_poiActors.Count > 0 && !_poiActors.ContainsKey(packet.TargetPoiId.Trim()))))
            || (!string.IsNullOrWhiteSpace(packet.TargetVehicleId) &&
                (packet.TargetVehicleId.Contains('|') || (_vehicleActors.Count > 0 && !_vehicleActors.ContainsKey(packet.TargetVehicleId.Trim())))))
        {
            Interlocked.Increment(ref _rejectedSybilCount);
            return new TelemetryProcessResult(
                Accepted: false,
                Reason: "Malformed telemetry packet, invalid coordinates/enum/array bounds, or unknown target",
                NullifierHash: packet?.Proof?.NullifierHash,
                ServerClassifiedState: Enum.IsDefined(packet?.ClientClassifiedState ?? KinematicState.Idle)
                    ? (packet?.ClientClassifiedState ?? KinematicState.Idle)
                    : KinematicState.Idle,
                Features: null);
        }

        long serverEpoch = _utcEpochProvider();
        if (packet.Proof.EpochBucket < serverEpoch - MaxPastEpochBuckets
            || packet.Proof.EpochBucket > serverEpoch + MaxFutureEpochBuckets)
        {
            Interlocked.Increment(ref _rejectedSybilCount);
            return new TelemetryProcessResult(
                Accepted: false,
                Reason: "Telemetry proof EpochBucket is outside the server freshness window",
                NullifierHash: packet.Proof.NullifierHash,
                ServerClassifiedState: packet.ClientClassifiedState,
                Features: null);
        }

        double[] accel = packet.AccelMagnitude64 ?? Array.Empty<double>();
        double[] rssi = packet.RssiSamplesDbm ?? Array.Empty<double>();
        double magVar = double.IsFinite(packet.MagVariance) && packet.MagVariance >= 0.0 ? packet.MagVariance : 0.0;

        long startTicks = Stopwatch.GetTimestamp();
        bool proofValid;
        try
        {
            string payloadCanonical = SchnorrNizkVerifier.BuildCanonicalPayload(
                packet.HexId,
                packet.NoisyLat,
                packet.NoisyLon,
                packet.ClientClassifiedState,
                packet.Proof.EpochBucket,
                packet.TargetPoiId,
                packet.TargetVehicleId,
                magVar,
                accel,
                rssi);

            proofValid = SchnorrNizkVerifier.VerifyProof(packet.Proof, payloadCanonical);
        }
        catch (ArgumentException)
        {
            proofValid = false;
        }
        catch (FormatException)
        {
            proofValid = false;
        }

        double verifyMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        RecordVerificationLatency(verifyMs);

        string normalizedNullifier = packet.Proof.NullifierHash;
        if (!proofValid)
        {
            Interlocked.Increment(ref _rejectedSybilCount);
            return new TelemetryProcessResult(
                Accepted: false,
                Reason: "Invalid Schnorr P-256 DLEQ/NIZK proof",
                NullifierHash: normalizedNullifier,
                ServerClassifiedState: packet.ClientClassifiedState,
                Features: null);
        }

        // Atomic in-memory + persistent epoch-scoped nullifier replay check BEFORE mutating actor state.
        lock (_epochReplayLock)
        {
            ConcurrentDictionary<string, byte> epochSet = _epochNullifiers.GetOrAdd(
                packet.Proof.EpochBucket,
                _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));

            if (epochSet.ContainsKey(normalizedNullifier))
            {
                Interlocked.Increment(ref _rejectedSybilCount);
                return new TelemetryProcessResult(
                    Accepted: false,
                    Reason: "Duplicate nullifier replay rejected for epoch",
                    NullifierHash: normalizedNullifier,
                    ServerClassifiedState: packet.ClientClassifiedState,
                    Features: null);
            }

            if (persistentNullifierRecorder != null &&
                !persistentNullifierRecorder(normalizedNullifier, packet.Proof.EpochBucket, packet.HexId))
            {
                Interlocked.Increment(ref _rejectedSybilCount);
                return new TelemetryProcessResult(
                    Accepted: false,
                    Reason: "Duplicate nullifier replay detected in persistent store",
                    NullifierHash: normalizedNullifier,
                    ServerClassifiedState: packet.ClientClassifiedState,
                    Features: null);
            }

            epochSet.TryAdd(normalizedNullifier, 0);
            PruneOldEpochsIfNeeded(serverEpoch);
        }

        Interlocked.Increment(ref _verifiedProofsCount);

        // DSP + Kinematic HMM + RF shadow density estimation.
        GaitFeatures features = Radix2Fft.ExtractFeatures(accel, magVar);

        string sensorKey = $"{packet.Proof.PublicKey.XHex}:{packet.Proof.PublicKey.YHex}";
        SensorActor sensorActor = _sensorActors.GetOrAdd(sensorKey, _ => new SensorActor());
        Volatile.Write(ref sensorActor.LastSeenUtcTicks, DateTime.UtcNow.Ticks);

        KinematicState serverState;
        lock (sensorActor.Sync)
        {
            serverState = sensorActor.Classifier.Update(features, magVar);
        }

        PruneSensorsIfNeeded();

        double rfDensity = RfShadowEstimator.EstimateDensity(rssi);
        if (!double.IsFinite(rfDensity))
        {
            rfDensity = 0.25;
        }
        rfDensity = Math.Clamp(rfDensity, 0.01, 0.99);

        // Buffer observations for target Hex / POI / Vehicle.
        string resolvedHexId = packet.HexId;

        if (_hexActors.TryGetValue(resolvedHexId, out HexActor? hexActor))
        {
            lock (hexActor.Sync)
            {
                hexActor.BufferObservation(rfDensity, serverState);
            }
        }

        PoiActor? targetPoi = null;
        if (!string.IsNullOrWhiteSpace(packet.TargetPoiId)
            && _poiActors.TryGetValue(packet.TargetPoiId.Trim(), out PoiActor? explicitPoi))
        {
            targetPoi = explicitPoi;
        }
        else if (serverState == KinematicState.Queueing)
        {
            targetPoi = FindNearestPoiInHex(resolvedHexId, packet.NoisyLat, packet.NoisyLon);
        }

        if (targetPoi != null)
        {
            lock (targetPoi.Sync)
            {
                targetPoi.BufferObservation(sensorKey, serverState, features.MicroStepDutyCycle, rfDensity);
            }
        }

        if (!string.IsNullOrWhiteSpace(packet.TargetVehicleId)
            && _vehicleActors.TryGetValue(packet.TargetVehicleId.Trim(), out VehicleActor? vehicleActor))
        {
            lock (vehicleActor.Sync)
            {
                vehicleActor.BufferObservation(sensorKey, serverState, rfDensity);
            }
        }

        return new TelemetryProcessResult(
            Accepted: true,
            Reason: "Accepted",
            NullifierHash: normalizedNullifier,
            ServerClassifiedState: serverState,
            Features: features);
    }

    public void ApplyShockwave(ShockwaveRequestDto req)
    {
        TryApplyShockwave(req, out _, out _);
    }

    public bool TryApplyShockwave(ShockwaveRequestDto? req, out string? error, out int statusCode)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.HexId))
        {
            error = "HexId is required.";
            statusCode = 400;
            return false;
        }

        string centerHexId = req.HexId.Trim();
        if (!_hexActors.ContainsKey(centerHexId))
        {
            error = $"Unknown HexId '{centerHexId}'.";
            statusCode = 404;
            return false;
        }

        if (!double.IsFinite(req.Intensity) || req.Intensity <= 0.0 || req.Intensity > 3.0)
        {
            error = "Intensity must be finite and within (0, 3.0].";
            statusCode = 400;
            return false;
        }

        if (string.IsNullOrWhiteSpace(req.ScenarioType))
        {
            error = "ScenarioType is required.";
            statusCode = 400;
            return false;
        }

        double intensity = req.Intensity;
        string scenario = req.ScenarioType.Trim().ToLowerInvariant();

        double centerQ, ring1Q, ring2Q;
        double centerT, ring1T, ring2T;

        if (scenario.Contains("storm", StringComparison.Ordinal)
            || scenario.Contains("tempest", StringComparison.Ordinal)
            || scenario.Contains("chuva", StringComparison.Ordinal))
        {
            centerQ = 0.70 * intensity;
            ring1Q = 0.42 * intensity;
            ring2Q = 0.20 * intensity;
            centerT = 0.65 * intensity;
            ring1T = 0.40 * intensity;
            ring2T = 0.18 * intensity;
        }
        else if (scenario.Contains("bus", StringComparison.Ordinal)
                 || scenario.Contains("falha", StringComparison.Ordinal)
                 || scenario.Contains("biarticulado", StringComparison.Ordinal)
                 || scenario.Contains("failure", StringComparison.Ordinal)
                 || scenario.Contains("transit", StringComparison.Ordinal))
        {
            centerQ = 0.55 * intensity;
            ring1Q = 0.28 * intensity;
            ring2Q = 0.10 * intensity;
            centerT = 0.95 * intensity;
            ring1T = 0.55 * intensity;
            ring2T = 0.22 * intensity;
        }
        else if (scenario.Contains("hospital", StringComparison.Ordinal)
                 || scenario.Contains("surge", StringComparison.Ordinal)
                 || scenario.Contains("pico", StringComparison.Ordinal)
                 || scenario.Contains("demand", StringComparison.Ordinal))
        {
            centerQ = 0.95 * intensity;
            ring1Q = 0.36 * intensity;
            ring2Q = 0.14 * intensity;
            centerT = 0.30 * intensity;
            ring1T = 0.16 * intensity;
            ring2T = 0.06 * intensity;
        }
        else
        {
            error = $"Unsupported ScenarioType '{req.ScenarioType}'.";
            statusCode = 400;
            return false;
        }

        IReadOnlyList<string> ring1 = GeoHexGrid.GetNeighbors(centerHexId);
        var ring1Set = new HashSet<string>(ring1, StringComparer.Ordinal);
        var ring2Set = new HashSet<string>(StringComparer.Ordinal);

        foreach (string n1 in ring1)
        {
            foreach (string n2 in GeoHexGrid.GetNeighbors(n1))
            {
                if (!string.Equals(n2, centerHexId, StringComparison.Ordinal) && !ring1Set.Contains(n2))
                {
                    ring2Set.Add(n2);
                }
            }
        }

        ApplyHexShock(centerHexId, centerQ, centerT);
        foreach (string n1 in ring1Set)
        {
            ApplyHexShock(n1, ring1Q, ring1T);
        }

        foreach (string n2 in ring2Set)
        {
            ApplyHexShock(n2, ring2Q, ring2T);
        }

        // Boost smoothed arrival pressure on POIs located in the epicenter and 1-hop ring.
        foreach (PoiActor poiActor in _poiActors.Values)
        {
            lock (poiActor.Sync)
            {
                if (string.Equals(poiActor.State.HexId, centerHexId, StringComparison.Ordinal))
                {
                    poiActor.SmoothedObservedQueueing += 6.0 * intensity;
                }
                else if (ring1Set.Contains(poiActor.State.HexId))
                {
                    poiActor.SmoothedObservedQueueing += 2.5 * intensity;
                }
            }
        }

        error = null;
        statusCode = 200;
        return true;
    }

    public void UpdateVehicleKinematics(string vehicleId, double lat, double lon, double bearing, double dwellSeconds)
    {
        if (string.IsNullOrWhiteSpace(vehicleId) || !_vehicleActors.TryGetValue(vehicleId, out VehicleActor? actor))
        {
            return;
        }

        lock (actor.Sync)
        {
            double cleanLat = double.IsFinite(lat) ? lat : actor.State.Lat;
            double cleanLon = double.IsFinite(lon) ? lon : actor.State.Lon;
            double cleanBearing = double.IsFinite(bearing) ? bearing : actor.State.Bearing;
            double cleanDwell = double.IsFinite(dwellSeconds) ? Math.Max(0.0, dwellSeconds) : actor.State.LastDwellSeconds;

            actor.State = actor.State with
            {
                Lat = cleanLat,
                Lon = cleanLon,
                Bearing = cleanBearing,
                LastDwellSeconds = cleanDwell
            };
        }
    }

    public void TickSimulationStep(double dtSeconds)
    {
        _stateLock.EnterWriteLock();
        try
        {
            double cleanDtSec = double.IsFinite(dtSeconds) ? Math.Clamp(dtSeconds, 0.05, 60.0) : 1.0;
        double dtMinutes = cleanDtSec / 60.0;
        double shockDecay = Math.Exp(-0.045 * cleanDtSec);

        // Stage 1: Snapshot and gently decay hex shockwaves, and compute per-hex RF densities.
        var hexShockQueue = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        var hexShockTransit = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        var hexRfDensity = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);

        foreach (KeyValuePair<string, HexActor> kvp in _hexActors)
        {
            HexActor actor = kvp.Value;
            lock (actor.Sync)
            {
                hexShockQueue[kvp.Key] = actor.QueueShockwaveModifier;
                hexShockTransit[kvp.Key] = actor.TransitShockwaveModifier;

                if (actor.TickPacketCount > 0)
                {
                    double avgRf = actor.TickRfSum / actor.TickPacketCount;
                    actor.EmaRfDensity = 0.65 * actor.EmaRfDensity + 0.35 * avgRf;
                }
                else
                {
                    actor.EmaRfDensity = 0.92 * actor.EmaRfDensity + 0.08 * 0.12;
                }

                hexRfDensity[kvp.Key] = Math.Clamp(
                    actor.EmaRfDensity + 0.25 * actor.QueueShockwaveModifier,
                    0.02,
                    0.99);

                actor.QueueShockwaveModifier *= shockDecay;
                if (actor.QueueShockwaveModifier < 0.004)
                {
                    actor.QueueShockwaveModifier = 0.0;
                }

                actor.TransitShockwaveModifier *= shockDecay;
                if (actor.TransitShockwaveModifier < 0.004)
                {
                    actor.TransitShockwaveModifier = 0.0;
                }

                actor.ResetTickBuffers();
            }
        }

        // Stage 2: Step every POI's QueueParticleFilter and collect per-hex queue wait pressures.
        var hexPoiWaitSum = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        var hexPoiMaxWait = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        var hexPoiMaxQueue = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        var hexPoiCount = new Dictionary<string, int>(_hexActors.Count, StringComparer.Ordinal);

        foreach (PoiActor poiActor in _poiActors.Values)
        {
            lock (poiActor.Sync)
            {
                string hexId = poiActor.State.HexId;
                double qShock = hexShockQueue.GetValueOrDefault(hexId, 0.0);
                double hexRf = hexRfDensity.GetValueOrDefault(hexId, 0.20);

                int activeUsers = poiActor.AdvanceActiveWindow(cleanDtSec);
                if (activeUsers > 0)
                {
                    poiActor.SmoothedObservedQueueing = 0.65 * poiActor.SmoothedObservedQueueing + 0.35 * activeUsers;
                }
                else
                {
                    poiActor.SmoothedObservedQueueing *= 0.90;
                }

                int effectiveObserved = Math.Max(
                    activeUsers,
                    (int)Math.Round(poiActor.SmoothedObservedQueueing + qShock * 6.5));

                if (poiActor.TickRfCount > 0)
                {
                    double avgPoiRf = poiActor.TickRfSum / poiActor.TickRfCount;
                    poiActor.LastRfDensity = 0.55 * poiActor.LastRfDensity + 0.45 * avgPoiRf;
                }
                else
                {
                    poiActor.LastRfDensity = 0.90 * poiActor.LastRfDensity + 0.10 * hexRf;
                }

                double effectiveRf = Math.Clamp(poiActor.LastRfDensity + 0.22 * qShock, 0.02, 0.98);

                if (poiActor.TickMicroStepCount > 0)
                {
                    double avgDuty = poiActor.TickMicroStepDutySum / poiActor.TickMicroStepCount;
                    double obsStepRate = avgDuty * poiActor.State.ServerCount * 4.0;
                    poiActor.LastMicroStepRatePerMin = 0.50 * poiActor.LastMicroStepRatePerMin + 0.50 * obsStepRate;
                }
                else
                {
                    poiActor.LastMicroStepRatePerMin = 0.85 * poiActor.LastMicroStepRatePerMin
                                                       + 0.15 * (poiActor.State.ServerCount * 1.4);
                }

                double effectiveMicroRate = Math.Max(0.20, poiActor.LastMicroStepRatePerMin / (1.0 + 0.40 * qShock));

                QueueEstimate estimate = poiActor.ParticleFilter.Step(
                    effectiveObserved,
                    effectiveMicroRate,
                    effectiveRf,
                    poiActor.State.ServerCount,
                    dtMinutes);

                poiActor.State = poiActor.State with
                {
                    CurrentEstimate = estimate,
                    RfDensity = Math.Round(effectiveRf, 3)
                };

                poiActor.ResetTickBuffers();

                hexPoiWaitSum[hexId] = hexPoiWaitSum.GetValueOrDefault(hexId, 0.0) + estimate.WaitMinutes;
                hexPoiCount[hexId] = hexPoiCount.GetValueOrDefault(hexId, 0) + 1;
                if (estimate.WaitMinutes > hexPoiMaxWait.GetValueOrDefault(hexId, 0.0))
                {
                    hexPoiMaxWait[hexId] = estimate.WaitMinutes;
                }

                if (estimate.QueueLength > hexPoiMaxQueue.GetValueOrDefault(hexId, 0.0))
                {
                    hexPoiMaxQueue[hexId] = estimate.QueueLength;
                }
            }
        }

        // Stage 3: Step every TransitVehicle's BusDwellKalmanInverter and collect hex transit load.
        var hexTransitLoadSum = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        var hexTransitLoadCount = new Dictionary<string, int>(_hexActors.Count, StringComparer.Ordinal);

        foreach (VehicleActor vehicleActor in _vehicleActors.Values)
        {
            lock (vehicleActor.Sync)
            {
                string busHexId = GeoHexGrid.LatLonToHexId(vehicleActor.State.Lat, vehicleActor.State.Lon);
                double tShock = hexShockTransit.GetValueOrDefault(busHexId, 0.0);

                int activeRiders = vehicleActor.AdvanceActiveWindow(cleanDtSec);
                if (activeRiders > 0)
                {
                    vehicleActor.SmoothedInTransitCount = 0.65 * vehicleActor.SmoothedInTransitCount + 0.35 * activeRiders;
                }
                else
                {
                    vehicleActor.SmoothedInTransitCount *= 0.90;
                }

                int effectiveInTransit = Math.Max(activeRiders, (int)Math.Round(vehicleActor.SmoothedInTransitCount));

                if (vehicleActor.TickRfCount > 0)
                {
                    double avgBusRf = vehicleActor.TickRfSum / vehicleActor.TickRfCount;
                    vehicleActor.LastRfDensity = 0.55 * vehicleActor.LastRfDensity + 0.45 * avgBusRf;
                }
                else
                {
                    vehicleActor.LastRfDensity = 0.92 * vehicleActor.LastRfDensity + 0.08 * 0.28;
                }

                double effectiveDwell = vehicleActor.State.LastDwellSeconds + tShock * 8.0;
                (double occPct, int estPax) = vehicleActor.KalmanInverter.Update(
                    effectiveDwell,
                    effectiveInTransit,
                    vehicleActor.LastRfDensity,
                    vehicleActor.State.Capacity);

                vehicleActor.State = vehicleActor.State with
                {
                    OccupancyPercent = occPct,
                    EstimatedPassengers = estPax
                };

                vehicleActor.ResetTickBuffers();

                double loadRatio = Math.Clamp(occPct / 100.0, 0.0, 1.3);
                hexTransitLoadSum[busHexId] = hexTransitLoadSum.GetValueOrDefault(busHexId, 0.0) + loadRatio;
                hexTransitLoadCount[busHexId] = hexTransitLoadCount.GetValueOrDefault(busHexId, 0) + 1;
            }
        }

        // Stage 4: Compute hex pressures, run SpatioTemporalGraphEngine, and update all Hex & POI forecasts.
        var currentHexPressures = new Dictionary<string, double>(_hexActors.Count, StringComparer.Ordinal);
        foreach (string hexId in _hexActors.Keys)
        {
            double poiContribution = 0.0;
            if (hexPoiCount.TryGetValue(hexId, out int count) && count > 0)
            {
                double avgWait = hexPoiWaitSum[hexId] / count;
                double maxWait = hexPoiMaxWait[hexId];
                double maxQueue = hexPoiMaxQueue.GetValueOrDefault(hexId, 0.0);
                double blendedWait = 0.45 * avgWait + 0.55 * maxWait;
                poiContribution = Math.Clamp(0.50 * (blendedWait / 7.0) + 0.50 * (maxQueue / 42.0), 0.0, 1.35);
            }

            double rf = hexRfDensity.GetValueOrDefault(hexId, 0.15);
            double qShock = hexShockQueue.GetValueOrDefault(hexId, 0.0);
            double pressure = Math.Clamp(poiContribution + 0.20 * rf + qShock, 0.02, 2.0);
            currentHexPressures[hexId] = pressure;
        }

        Dictionary<string, double[]> hexForecasts = _graphEngine.StepAndForecast(currentHexPressures);

        foreach (KeyValuePair<string, HexActor> kvp in _hexActors)
        {
            string hexId = kvp.Key;
            double pressure = currentHexPressures[hexId];
            double rf = hexRfDensity.GetValueOrDefault(hexId, 0.15);
            double tShock = hexShockTransit.GetValueOrDefault(hexId, 0.0);

            double avgBusLoad = hexTransitLoadCount.TryGetValue(hexId, out int busCnt) && busCnt > 0
                ? hexTransitLoadSum[hexId] / busCnt
                : 0.0;
            double transitDelay = Math.Clamp(0.15 * pressure + 0.45 * avgBusLoad + tShock, 0.0, 2.0);

            double forecast15m = hexForecasts.TryGetValue(hexId, out double[]? fc) ? fc[2] : pressure;

            lock (kvp.Value.Sync)
            {
                kvp.Value.State = kvp.Value.State with
                {
                    QueuePressure = Math.Round(pressure, 3),
                    RfShadowDensity = Math.Round(rf, 3),
                    TransitDelayFactor = Math.Round(transitDelay, 3),
                    ForecastPressure15m = Math.Round(forecast15m, 3)
                };
            }
        }

        foreach (PoiActor poiActor in _poiActors.Values)
        {
            lock (poiActor.Sync)
            {
                double arrivalPressure = currentHexPressures.GetValueOrDefault(poiActor.State.HexId, 0.15);
                double[] poiForecast = _graphEngine.ForecastPoi(
                    poiActor.State.HexId,
                    poiActor.State.CurrentEstimate.WaitMinutes,
                    arrivalPressure);

                poiActor.State = poiActor.State with
                {
                    ForecastPlus5_10_15Min = poiForecast
                };
            }
        }
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    public CityBootstrapDto GetBootstrapSnapshot()
    {
        _stateLock.EnterReadLock();
        try
        {
            var hexCells = new List<HexCellStateDto>(_hexActors.Count);
            foreach (HexActor hexActor in _hexActors.Values)
            {
                lock (hexActor.Sync)
                {
                    HexCellStateDto s = hexActor.State;
                    double[][] boundaryCopy = new double[s.BoundaryLatLon.Length][];
                    for (int i = 0; i < s.BoundaryLatLon.Length; i++)
                    {
                        boundaryCopy[i] = new[] { s.BoundaryLatLon[i][0], s.BoundaryLatLon[i][1] };
                    }

                    hexCells.Add(s with { BoundaryLatLon = boundaryCopy });
                }
            }
            hexCells.Sort((a, b) => string.CompareOrdinal(a.HexId, b.HexId));

            List<PoiStateDto> pois = SnapshotPoisInternal();
            List<TransitVehicleStateDto> vehicles = SnapshotVehiclesInternal();

            double avgMs;
            lock (_auditLock)
            {
                avgMs = _avgVerificationMs;
            }

            var audit = new CryptoAuditSnapshotDto(
                VerifiedProofsCount: Interlocked.Read(ref _verifiedProofsCount),
                RejectedSybilCount: Interlocked.Read(ref _rejectedSybilCount),
                AvgVerificationMs: Math.Round(avgMs, 3),
                EpsilonBudget: EpsilonBudget);

            return new CityBootstrapDto(hexCells, pois, vehicles, audit);
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    public IReadOnlyList<PoiStateDto> GetPoisSnapshot()
    {
        _stateLock.EnterReadLock();
        try
        {
            return SnapshotPoisInternal().AsReadOnly();
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    public IReadOnlyList<TransitVehicleStateDto> GetVehiclesSnapshot()
    {
        _stateLock.EnterReadLock();
        try
        {
            return SnapshotVehiclesInternal().AsReadOnly();
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    private List<PoiStateDto> SnapshotPoisInternal()
    {
        var pois = new List<PoiStateDto>(_poiActors.Count);
        foreach (PoiActor poiActor in _poiActors.Values)
        {
            lock (poiActor.Sync)
            {
                PoiStateDto s = poiActor.State;
                double[] fc = s.ForecastPlus5_10_15Min is { Length: 3 }
                    ? new[] { s.ForecastPlus5_10_15Min[0], s.ForecastPlus5_10_15Min[1], s.ForecastPlus5_10_15Min[2] }
                    : new[] { 0.0, 0.0, 0.0 };
                pois.Add(s with { ForecastPlus5_10_15Min = fc });
            }
        }
        pois.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return pois;
    }

    private List<TransitVehicleStateDto> SnapshotVehiclesInternal()
    {
        var vehicles = new List<TransitVehicleStateDto>(_vehicleActors.Count);
        foreach (VehicleActor vehicleActor in _vehicleActors.Values)
        {
            lock (vehicleActor.Sync)
            {
                vehicles.Add(vehicleActor.State);
            }
        }
        vehicles.Sort((a, b) => string.CompareOrdinal(a.VehicleId, b.VehicleId));
        return vehicles;
    }

    private void ApplyHexShock(string hexId, double queueBoost, double transitBoost)
    {
        if (!_hexActors.TryGetValue(hexId, out HexActor? hexActor))
        {
            return;
        }

        lock (hexActor.Sync)
        {
            hexActor.QueueShockwaveModifier = Math.Clamp(hexActor.QueueShockwaveModifier + queueBoost, 0.0, 2.5);
            hexActor.TransitShockwaveModifier = Math.Clamp(hexActor.TransitShockwaveModifier + transitBoost, 0.0, 2.5);

            double nextPressure = Math.Clamp(hexActor.State.QueuePressure + queueBoost, 0.02, 2.0);
            double nextTransit = Math.Clamp(hexActor.State.TransitDelayFactor + transitBoost, 0.0, 2.0);
            double nextForecast = Math.Clamp(Math.Max(hexActor.State.ForecastPressure15m, nextPressure * 0.92), 0.02, 2.0);

            hexActor.State = hexActor.State with
            {
                QueuePressure = Math.Round(nextPressure, 3),
                TransitDelayFactor = Math.Round(nextTransit, 3),
                ForecastPressure15m = Math.Round(nextForecast, 3)
            };
        }
    }

    private PoiActor? FindNearestPoiInHex(string hexId, double lat, double lon)
    {
        PoiActor? best = null;
        double bestDistSq = double.PositiveInfinity;
        double cosLat = Math.Cos(lat * DegToRad);

        foreach (PoiActor poiActor in _poiActors.Values)
        {
            string pHex;
            double pLat, pLon;
            lock (poiActor.Sync)
            {
                pHex = poiActor.State.HexId;
                pLat = poiActor.State.Lat;
                pLon = poiActor.State.Lon;
            }

            if (!string.Equals(pHex, hexId, StringComparison.Ordinal))
            {
                continue;
            }

            double dNorth = (pLat - lat) * DegToRad * EarthRadiusMeters;
            double dEast = (pLon - lon) * DegToRad * EarthRadiusMeters * cosLat;
            double distSq = dNorth * dNorth + dEast * dEast;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = poiActor;
            }
        }

        return best;
    }

    private void RecordVerificationLatency(double elapsedMs)
    {
        if (!double.IsFinite(elapsedMs) || elapsedMs < 0.0)
        {
            return;
        }

        lock (_auditLock)
        {
            _verificationSamples++;
            if (_verificationSamples <= 50)
            {
                _avgVerificationMs += (elapsedMs - _avgVerificationMs) / _verificationSamples;
            }
            else
            {
                // Exponential moving average keeps latency metric responsive over long runs.
                _avgVerificationMs = 0.96 * _avgVerificationMs + 0.04 * elapsedMs;
            }
        }
    }

    private void PruneOldEpochsIfNeeded(long serverUtcEpoch)
    {
        if (_epochNullifiers.Count <= 128)
        {
            return;
        }

        long cutoff = serverUtcEpoch - MaxEpochRetentionBuckets;
        foreach (long epoch in _epochNullifiers.Keys)
        {
            if (epoch < cutoff)
            {
                _epochNullifiers.TryRemove(epoch, out _);
            }
        }
    }

    private void PruneSensorsIfNeeded()
    {
        if (_sensorActors.Count <= _maxSensorActors)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pruningSensors, 1, 0) != 0)
        {
            return;
        }

        try
        {
            int excess = _sensorActors.Count - _maxSensorActors;
            if (excess <= 0)
            {
                return;
            }

            int batchSize = Math.Max(1, _maxSensorActors / 8);
            int toRemoveCount = Math.Min(_sensorActors.Count, excess + batchSize);
            var oldest = _sensorActors
                .Select(kvp => (kvp.Key, Ticks: Volatile.Read(ref kvp.Value.LastSeenUtcTicks)))
                .OrderBy(item => item.Ticks)
                .Take(toRemoveCount)
                .ToList();

            foreach (var item in oldest)
            {
                _sensorActors.TryRemove(item.Key, out _);
            }
        }
        finally
        {
            Volatile.Write(ref _pruningSensors, 0);
        }
    }

    private sealed class HexActor
    {
        public readonly object Sync = new();
        public HexCellStateDto State;

        public double QueueShockwaveModifier;
        public double TransitShockwaveModifier;
        public double EmaRfDensity = 0.15;

        public int TickPacketCount;
        public double TickRfSum;

        public HexActor(HexCellStateDto initialState)
        {
            State = initialState;
        }

        public void BufferObservation(double rfDensity, KinematicState state)
        {
            TickPacketCount++;
            double stateBias = state == KinematicState.Queueing ? 0.08 : 0.0;
            TickRfSum += Math.Clamp(rfDensity + stateBias, 0.01, 0.99);
        }

        public void ResetTickBuffers()
        {
            TickPacketCount = 0;
            TickRfSum = 0.0;
        }
    }

    private sealed class TtlEntry
    {
        public double Remaining;
        public TtlEntry(double remaining) => Remaining = remaining;
    }

    private sealed class PoiActor
    {
        private const double ActiveWindowSeconds = 18.0;

        public readonly object Sync = new();
        public readonly QueueParticleFilter ParticleFilter;
        public PoiStateDto State;

        public readonly Dictionary<string, TtlEntry> ActiveQueueingTtl = new(StringComparer.Ordinal);
        private readonly List<string> _expiredKeys = new();

        public double TickMicroStepDutySum;
        public int TickMicroStepCount;
        public double TickRfSum;
        public int TickRfCount;

        public double SmoothedObservedQueueing;
        public double LastRfDensity;
        public double LastMicroStepRatePerMin;

        public PoiActor(PoiStateDto initialState)
        {
            State = initialState;
            double initialMu = Math.Clamp(initialState.CurrentEstimate.ServiceRatePerMin, 0.3, 10.0);
            ParticleFilter = new QueueParticleFilter(particleCount: 250, initialServiceRatePerMin: initialMu);
            LastRfDensity = initialState.RfDensity;
            SmoothedObservedQueueing = initialState.CurrentEstimate.QueueLength * 0.28;
            LastMicroStepRatePerMin = initialState.ServerCount * initialMu;

            // Warm the particle cloud around the seeded baseline without overwriting initial State.
            if (initialState.CurrentEstimate.QueueLength > 0.5)
            {
                int seedObs = Math.Max(1, (int)Math.Round(SmoothedObservedQueueing));
                for (int i = 0; i < 3; i++)
                {
                    ParticleFilter.Step(seedObs, LastMicroStepRatePerMin, LastRfDensity, initialState.ServerCount, 0.25);
                }
            }
        }

        public void BufferObservation(string sensorKey, KinematicState state, double microStepDutyCycle, double rfDensity)
        {
            TickRfSum += rfDensity;
            TickRfCount++;

            if (state == KinematicState.Queueing)
            {
                if (ActiveQueueingTtl.TryGetValue(sensorKey, out TtlEntry? entry))
                {
                    entry.Remaining = ActiveWindowSeconds;
                }
                else
                {
                    ActiveQueueingTtl[sensorKey] = new TtlEntry(ActiveWindowSeconds);
                }

                TickMicroStepDutySum += Math.Clamp(microStepDutyCycle, 0.0, 1.0);
                TickMicroStepCount++;
            }
            else
            {
                ActiveQueueingTtl.Remove(sensorKey);
            }
        }

        public int AdvanceActiveWindow(double dtSeconds)
        {
            if (ActiveQueueingTtl.Count == 0)
            {
                return 0;
            }

            _expiredKeys.Clear();
            foreach (KeyValuePair<string, TtlEntry> kvp in ActiveQueueingTtl)
            {
                kvp.Value.Remaining -= dtSeconds;
                if (kvp.Value.Remaining <= 0.0)
                {
                    _expiredKeys.Add(kvp.Key);
                }
            }

            foreach (string key in _expiredKeys)
            {
                ActiveQueueingTtl.Remove(key);
            }

            return ActiveQueueingTtl.Count;
        }

        public void ResetTickBuffers()
        {
            TickMicroStepDutySum = 0.0;
            TickMicroStepCount = 0;
            TickRfSum = 0.0;
            TickRfCount = 0;
        }
    }

    private sealed class VehicleActor
    {
        private const double ActiveWindowSeconds = 18.0;

        public readonly object Sync = new();
        public readonly BusDwellKalmanInverter KalmanInverter;
        public TransitVehicleStateDto State;

        public readonly Dictionary<string, TtlEntry> ActiveInTransitTtl = new(StringComparer.Ordinal);
        private readonly List<string> _expiredKeys = new();

        public double TickRfSum;
        public int TickRfCount;

        public double SmoothedInTransitCount;
        public double LastRfDensity = 0.28;

        public VehicleActor(TransitVehicleStateDto initialState)
        {
            State = initialState;
            KalmanInverter = new BusDwellKalmanInverter(initialState.Capacity, initialState.EstimatedPassengers);
            SmoothedInTransitCount = initialState.EstimatedPassengers * 0.22;
        }

        public void BufferObservation(string sensorKey, KinematicState state, double rfDensity)
        {
            TickRfSum += rfDensity;
            TickRfCount++;

            if (state == KinematicState.InTransit)
            {
                if (ActiveInTransitTtl.TryGetValue(sensorKey, out TtlEntry? entry))
                {
                    entry.Remaining = ActiveWindowSeconds;
                }
                else
                {
                    ActiveInTransitTtl[sensorKey] = new TtlEntry(ActiveWindowSeconds);
                }
            }
            else
            {
                ActiveInTransitTtl.Remove(sensorKey);
            }
        }

        public int AdvanceActiveWindow(double dtSeconds)
        {
            if (ActiveInTransitTtl.Count == 0)
            {
                return 0;
            }

            _expiredKeys.Clear();
            foreach (KeyValuePair<string, TtlEntry> kvp in ActiveInTransitTtl)
            {
                kvp.Value.Remaining -= dtSeconds;
                if (kvp.Value.Remaining <= 0.0)
                {
                    _expiredKeys.Add(kvp.Key);
                }
            }

            foreach (string key in _expiredKeys)
            {
                ActiveInTransitTtl.Remove(key);
            }

            return ActiveInTransitTtl.Count;
        }

        public void ResetTickBuffers()
        {
            TickRfSum = 0.0;
            TickRfCount = 0;
        }
    }

    private sealed class SensorActor
    {
        public readonly object Sync = new();
        public readonly KinematicHmmClassifier Classifier = new();
        public long LastSeenUtcTicks = DateTime.UtcNow.Ticks;
    }
}
