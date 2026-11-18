using System.Numerics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.SignalR;
using Tessera.Api.Actors;
using Tessera.Api.Crypto;
using Tessera.Api.Data;
using Tessera.Api.Domain;
using Tessera.Api.Hubs;
using Tessera.Api.MathEngine;

namespace Tessera.Api.Simulator;

public sealed class CitySimulationBackgroundService : BackgroundService
{
    private const int CitizenCount = 960;
    private const int CohortBatchSize = 16;

    private readonly UrbanMeshActorSystem _actorSystem;
    private readonly SqliteCityStore _store;
    private readonly IHubContext<UrbanPulseHub> _hubContext;
    private readonly ILogger<CitySimulationBackgroundService> _logger;

    public CitySimulationBackgroundService(
        UrbanMeshActorSystem actorSystem,
        SqliteCityStore store,
        IHubContext<UrbanPulseHub> hubContext,
        ILogger<CitySimulationBackgroundService> logger)
    {
        _actorSystem = actorSystem;
        _store = store;
        _hubContext = hubContext;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var pois = _actorSystem.GetPoisSnapshot();
            var vehicles = _actorSystem.GetVehiclesSnapshot();

            var citizens = InitializeCitizens(pois.Count, vehicles.Count);
            var busStates = InitializeBusStates(vehicles);
            var rng = Random.Shared;

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            long tick = 0;

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    tick++;

                    pois = _actorSystem.GetPoisSnapshot();
                    vehicles = _actorSystem.GetVehiclesSnapshot();

                    UpdateBusKinematics(busStates, 1.0, rng);
                    AdvanceCitizenStateMachines(citizens, pois, busStates, tick, rng);

                    int startIndex = (int)((tick * CohortBatchSize) % CitizenCount);
                    long baseEpochBucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / UrbanMeshActorSystem.EpochBucketSeconds;

                    for (int offset = 0; offset < CohortBatchSize; offset++)
                    {
                        var citizen = citizens[(startIndex + offset) % CitizenCount];
                        if (citizen.LastSubmittedEpochBucket == baseEpochBucket)
                        {
                            continue;
                        }

                        var packet = BuildValidTelemetryPacket(citizen, pois, busStates, baseEpochBucket, rng);
                        _actorSystem.ProcessTelemetry(packet);
                    }

                    if (tick % 10 == 0 && pois.Count > 0)
                    {
                        var targetCitizen = citizens[(int)(tick % CitizenCount)];
                        var sybilPacket = BuildTamperedSybilPacket(targetCitizen, pois, baseEpochBucket, rng);
                        _actorSystem.ProcessTelemetry(sybilPacket);
                    }

                    _actorSystem.TickSimulationStep(1.0);

                    if (tick % 5 == 0)
                    {
                        _store.SaveQueueSnapshots(_actorSystem.GetPoisSnapshot());
                    }

                    var snapshot = _actorSystem.GetBootstrapSnapshot();
                    await _hubContext.Clients.All.SendAsync("ReceiveCityUpdate", snapshot, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error during Tessera simulation tick {Tick}.", tick);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Clean graceful shutdown.
        }
    }

    private static List<VirtualCitizen> InitializeCitizens(int poiCount, int vehicleCount)
    {
        var citizens = new List<VirtualCitizen>(CitizenCount);
        var rng = Random.Shared;
        int transitCitizenStart = (CitizenCount * 4) / 5;
        Span<byte> keyBytes = stackalloc byte[32];

        for (int i = 0; i < CitizenCount; i++)
        {
            BigInteger secretKey;
            while (true)
            {
                RandomNumberGenerator.Fill(keyBytes);
                var rawKey = new BigInteger((ReadOnlySpan<byte>)keyBytes, isUnsigned: true, isBigEndian: true);
                if (rawKey >= BigInteger.One && rawKey < P256Curve.N)
                {
                    secretKey = rawKey;
                    break;
                }
            }

            bool isTransitRider = i >= transitCitizenStart && vehicleCount > 0;
            int targetIndex = isTransitRider
                ? (i - transitCitizenStart) % vehicleCount
                : (poiCount > 0 ? i % poiCount : 0);

            KinematicState initialState = isTransitRider
                ? KinematicState.InTransit
                : (i % 5) switch
                {
                    0 => KinematicState.Walking,
                    1 or 2 or 3 => KinematicState.Queueing,
                    _ => KinematicState.Idle
                };

            citizens.Add(new VirtualCitizen
            {
                Id = i,
                SecretKey = secretKey,
                IsTransitRider = isTransitRider,
                TargetIndex = targetIndex,
                State = initialState,
                PhaseOffset = rng.NextDouble() * 2.0 * Math.PI,
                LastSubmittedEpochBucket = long.MinValue
            });
        }

        return citizens;
    }

    private static List<BusRouteState> InitializeBusStates(IReadOnlyList<TransitVehicleStateDto> vehicles)
    {
        var l203Waypoints = new (double Lat, double Lon)[]
        {
            (-25.4125, -49.2630),
            (-25.4188, -49.2662),
            (-25.4245, -49.2688),
            (-25.4284, -49.2705),
            (-25.4322, -49.2725),
            (-25.4352, -49.2742),
            (-25.4385, -49.2795),
            (-25.4435, -49.2855)
        };

        var l500Waypoints = new (double Lat, double Lon)[]
        {
            (-25.4310, -49.2710),
            (-25.4322, -49.2665),
            (-25.4368, -49.2635),
            (-25.4412, -49.2602),
            (-25.4455, -49.2565)
        };

        var l607Waypoints = new (double Lat, double Lon)[]
        {
            (-25.4352, -49.2742),
            (-25.4358, -49.2798),
            (-25.4388, -49.2872),
            (-25.4425, -49.2845),
            (-25.4445, -49.2825)
        };

        var l020Waypoints = new (double Lat, double Lon)[]
        {
            (-25.4240, -49.2865),
            (-25.4215, -49.2735),
            (-25.4216, -49.2618),
            (-25.4295, -49.2560),
            (-25.4366, -49.2577),
            (-25.4415, -49.2695),
            (-25.4378, -49.2804),
            (-25.4302, -49.2896)
        };

        var list = new List<BusRouteState>(vehicles.Count);
        foreach (var v in vehicles)
        {
            var (waypoints, isLoop, startSeg, direction, speedMps) = v.VehicleId switch
            {
                "BUS-L203-01" => (l203Waypoints, false, 0, 1, 11.5),
                "BUS-L203-02" => (l203Waypoints, false, 5, -1, 11.5),
                "BUS-L500-01" => (l500Waypoints, false, 1, 1, 13.0),
                "BUS-L500-02" => (l500Waypoints, false, 3, -1, 13.0),
                "BUS-L607-01" => (l607Waypoints, false, 0, 1, 11.0),
                "BUS-L607-02" => (l607Waypoints, false, 3, -1, 11.0),
                "BUS-L020-01" => (l020Waypoints, true, 1, 1, 10.5),
                "BUS-L020-02" => (l020Waypoints, true, 4, 1, 10.5),
                _ => (l020Waypoints, true, 0, 1, 10.0)
            };

            var startPt = waypoints[Math.Clamp(startSeg, 0, waypoints.Length - 1)];
            list.Add(new BusRouteState
            {
                VehicleId = v.VehicleId,
                Waypoints = waypoints,
                IsLoop = isLoop,
                SegmentIndex = startSeg,
                SegmentProgress = 0.0,
                Direction = direction,
                SpeedMetersPerSec = speedMps,
                DwellRemainingSeconds = 0.0,
                LastDwellSeconds = v.LastDwellSeconds,
                CurrentLat = startPt.Lat,
                CurrentLon = startPt.Lon,
                Bearing = v.Bearing
            });
        }

        return list;
    }

    private void UpdateBusKinematics(List<BusRouteState> busStates, double dtSeconds, Random rng)
    {
        foreach (var bus in busStates)
        {
            if (bus.Waypoints.Length < 2)
            {
                continue;
            }

            if (bus.DwellRemainingSeconds > 0.0)
            {
                bus.DwellRemainingSeconds = Math.Max(0.0, bus.DwellRemainingSeconds - dtSeconds);
                _actorSystem.UpdateVehicleKinematics(
                    bus.VehicleId,
                    bus.CurrentLat,
                    bus.CurrentLon,
                    bus.Bearing,
                    bus.LastDwellSeconds);
                continue;
            }

            int nextIdx = GetNextWaypointIndex(bus);
            var p1 = bus.Waypoints[bus.SegmentIndex];
            var p2 = bus.Waypoints[nextIdx];

            double segMeters = Math.Max(20.0, HaversineMeters(p1.Lat, p1.Lon, p2.Lat, p2.Lon));
            bus.SegmentProgress += (bus.SpeedMetersPerSec * dtSeconds) / segMeters;

            if (bus.SegmentProgress >= 1.0)
            {
                bus.SegmentProgress = 0.0;
                bus.SegmentIndex = nextIdx;

                if (!bus.IsLoop)
                {
                    if (bus.SegmentIndex == bus.Waypoints.Length - 1)
                    {
                        bus.Direction = -1;
                    }
                    else if (bus.SegmentIndex == 0)
                    {
                        bus.Direction = 1;
                    }
                }

                double dwell = 6.0 + rng.NextDouble() * 12.0;
                bus.LastDwellSeconds = Math.Round(dwell, 1);
                bus.DwellRemainingSeconds = dwell;

                var stopPt = bus.Waypoints[bus.SegmentIndex];
                var aheadPt = bus.Waypoints[GetNextWaypointIndex(bus)];
                bus.CurrentLat = stopPt.Lat;
                bus.CurrentLon = stopPt.Lon;
                bus.Bearing = ComputeBearing(stopPt.Lat, stopPt.Lon, aheadPt.Lat, aheadPt.Lon);
            }
            else
            {
                bus.CurrentLat = p1.Lat + (p2.Lat - p1.Lat) * bus.SegmentProgress;
                bus.CurrentLon = p1.Lon + (p2.Lon - p1.Lon) * bus.SegmentProgress;
                bus.Bearing = ComputeBearing(p1.Lat, p1.Lon, p2.Lat, p2.Lon);
            }

            _actorSystem.UpdateVehicleKinematics(
                bus.VehicleId,
                bus.CurrentLat,
                bus.CurrentLon,
                bus.Bearing,
                bus.LastDwellSeconds);
        }
    }

    private static int GetNextWaypointIndex(BusRouteState bus)
    {
        if (bus.IsLoop)
        {
            return (bus.SegmentIndex + 1) % bus.Waypoints.Length;
        }

        int candidate = bus.SegmentIndex + bus.Direction;
        if (candidate >= bus.Waypoints.Length)
        {
            return bus.Waypoints.Length - 2;
        }

        if (candidate < 0)
        {
            return 1;
        }

        return candidate;
    }

    private static void AdvanceCitizenStateMachines(
        List<VirtualCitizen> citizens,
        IReadOnlyList<PoiStateDto> pois,
        List<BusRouteState> busStates,
        long tick,
        Random rng)
    {
        foreach (var c in citizens)
        {
            double roll = rng.NextDouble();
            if (c.IsTransitRider && busStates.Count > 0)
            {
                var bus = busStates[c.TargetIndex % busStates.Count];
                if (bus.DwellRemainingSeconds > 0.0 && roll < 0.08)
                {
                    c.State = c.State == KinematicState.InTransit
                        ? KinematicState.Walking
                        : KinematicState.InTransit;
                }
                else if (bus.DwellRemainingSeconds <= 0.0 && c.State != KinematicState.InTransit && roll < 0.35)
                {
                    c.State = KinematicState.InTransit;
                }
            }
            else if (pois.Count > 0)
            {
                if (roll < 0.04)
                {
                    c.State = c.State switch
                    {
                        KinematicState.Walking => KinematicState.Queueing,
                        KinematicState.Queueing => roll < 0.02 ? KinematicState.Walking : KinematicState.Idle,
                        KinematicState.Idle => KinematicState.Queueing,
                        _ => KinematicState.Queueing
                    };
                }

                if (tick % 30 == 0 && c.State == KinematicState.Walking && rng.NextDouble() < 0.25)
                {
                    c.TargetIndex = rng.Next(pois.Count);
                }
            }
        }
    }

    private static TelemetryPacketDto BuildValidTelemetryPacket(
        VirtualCitizen citizen,
        IReadOnlyList<PoiStateDto> pois,
        List<BusRouteState> busStates,
        long baseEpochBucket,
        Random rng)
    {
        double trueLat = -25.4284;
        double trueLon = -49.2733;
        string? targetPoiId = null;
        string? targetVehicleId = null;
        double crowdHint = 0.55;

        if (citizen.IsTransitRider && busStates.Count > 0)
        {
            var bus = busStates[citizen.TargetIndex % busStates.Count];
            targetVehicleId = bus.VehicleId;
            trueLat = bus.CurrentLat + (rng.NextDouble() - 0.5) * 0.00012;
            trueLon = bus.CurrentLon + (rng.NextDouble() - 0.5) * 0.00012;
            crowdHint = 0.68;
        }
        else if (pois.Count > 0)
        {
            var poi = pois[citizen.TargetIndex % pois.Count];
            targetPoiId = poi.Id;
            trueLat = poi.Lat + (rng.NextDouble() - 0.5) * 0.00025;
            trueLon = poi.Lon + (rng.NextDouble() - 0.5) * 0.00025;
            crowdHint = Math.Clamp(poi.RfDensity, 0.2, 0.95);
        }

        string hexId = GeoHexGrid.LatLonToHexId(trueLat, trueLon);
        var (noisyLat, noisyLon, _) = GeoIndistinguishability.ApplyPlanarLaplace(trueLat, trueLon, 0.025);

        long epochBucket = baseEpochBucket;
        citizen.LastSubmittedEpochBucket = epochBucket;

        var accel64 = GenerateAccelWaveform64(citizen.State, citizen.PhaseOffset, rng);
        double magVariance = ComputeVariance(accel64);
        var rssiSamples = GenerateRssiSamples(citizen.State, crowdHint, rng);

        string canonicalPayload = SchnorrNizkVerifier.BuildCanonicalPayload(
            hexId,
            noisyLat,
            noisyLon,
            citizen.State,
            epochBucket,
            targetPoiId,
            targetVehicleId,
            magVariance,
            accel64,
            rssiSamples);

        var proof = SchnorrNizkVerifier.GenerateProof(
            citizen.SecretKey,
            canonicalPayload,
            hexId,
            epochBucket);

        return new TelemetryPacketDto(
            HexId: hexId,
            TargetPoiId: targetPoiId,
            TargetVehicleId: targetVehicleId,
            NoisyLat: noisyLat,
            NoisyLon: noisyLon,
            AccelMagnitude64: accel64,
            MagVariance: magVariance,
            RssiSamplesDbm: rssiSamples,
            ClientClassifiedState: citizen.State,
            Proof: proof);
    }

    private static TelemetryPacketDto BuildTamperedSybilPacket(
        VirtualCitizen citizen,
        IReadOnlyList<PoiStateDto> pois,
        long baseEpochBucket,
        Random rng)
    {
        var poi = pois[rng.Next(pois.Count)];
        string hexId = poi.HexId;
        var (noisyLat, noisyLon, _) = GeoIndistinguishability.ApplyPlanarLaplace(poi.Lat, poi.Lon, 0.025);
        long epochBucket = baseEpochBucket;

        var accel64 = GenerateAccelWaveform64(KinematicState.Queueing, citizen.PhaseOffset, rng);
        double magVariance = ComputeVariance(accel64);
        var rssiSamples = GenerateRssiSamples(KinematicState.Queueing, 0.85, rng);

        string canonicalPayload = SchnorrNizkVerifier.BuildCanonicalPayload(
            hexId,
            noisyLat,
            noisyLon,
            KinematicState.Queueing,
            epochBucket,
            poi.Id,
            null,
            magVariance,
            accel64,
            rssiSamples);

        var validProof = SchnorrNizkVerifier.GenerateProof(
            citizen.SecretKey,
            canonicalPayload,
            hexId,
            epochBucket);

        char flipped = validProof.ResponseZHex[0] == 'f' ? 'a' : 'f';
        string tamperedZ = flipped + validProof.ResponseZHex[1..];
        var tamperedProof = validProof with { ResponseZHex = tamperedZ };

        return new TelemetryPacketDto(
            HexId: hexId,
            TargetPoiId: poi.Id,
            TargetVehicleId: null,
            NoisyLat: noisyLat,
            NoisyLon: noisyLon,
            AccelMagnitude64: accel64,
            MagVariance: magVariance,
            RssiSamplesDbm: rssiSamples,
            ClientClassifiedState: KinematicState.Queueing,
            Proof: tamperedProof);
    }

    private static double[] GenerateAccelWaveform64(KinematicState state, double phase, Random rng)
    {
        var samples = new double[64];
        const double sampleRateHz = 16.0;

        for (int n = 0; n < 64; n++)
        {
            double t = n / sampleRateHz;
            double noise = SampleGaussian(rng);

            samples[n] = state switch
            {
                KinematicState.Walking =>
                    9.81
                    + 2.35 * Math.Sin(2.0 * Math.PI * 1.5 * t + phase)
                    + 0.45 * Math.Sin(2.0 * Math.PI * 3.0 * t + phase * 0.5)
                    + 0.14 * noise,

                KinematicState.Queueing =>
                    9.81
                    + 0.07 * Math.Sin(2.0 * Math.PI * 0.35 * t + phase)
                    + (((n / 8) % 2 == 0)
                        ? 0.42 * Math.Sin(2.0 * Math.PI * 1.0 * t + phase)
                        : 0.03 * Math.Sin(2.0 * Math.PI * 0.8 * t))
                    + 0.05 * noise,

                KinematicState.InTransit =>
                    9.81
                    + 1.75 * Math.Sin(2.0 * Math.PI * 5.2 * t + phase)
                    + 0.45 * Math.Sin(2.0 * Math.PI * 6.2 * t + phase * 0.3)
                    + 0.30 * noise,

                _ =>
                    9.81 + 0.03 * noise
            };
        }

        return samples;
    }

    private static double[] GenerateRssiSamples(KinematicState state, double crowdHint, Random rng)
    {
        const int count = 16;
        var samples = new double[count];
        double baseRssi = state == KinematicState.InTransit
            ? -74.0 - crowdHint * 6.0
            : -66.0 - crowdHint * 10.0;
        double sigma = 2.0 + crowdHint * 7.5;

        for (int i = 0; i < count; i++)
        {
            double fade = (i % 5 == 0 && rng.NextDouble() < crowdHint) ? -6.0 : 0.0;
            samples[i] = Math.Round(baseRssi + sigma * SampleGaussian(rng) + fade, 2);
        }

        return samples;
    }

    private static double ComputeVariance(double[] values)
    {
        if (values.Length == 0)
        {
            return 0.0;
        }

        double sum = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            sum += values[i];
        }

        double mean = sum / values.Length;
        double sqDiff = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            double d = values[i] - mean;
            sqDiff += d * d;
        }

        return sqDiff / values.Length;
    }

    private static double SampleGaussian(Random rng)
    {
        double u1 = Math.Clamp(rng.NextDouble(), 1e-9, 1.0 - 1e-9);
        double u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    private static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double r = 6371000.0;
        double dLat = (lat2 - lat1) * (Math.PI / 180.0);
        double dLon = (lon2 - lon1) * (Math.PI / 180.0);
        double a = Math.Sin(dLat / 2.0) * Math.Sin(dLat / 2.0)
            + Math.Cos(lat1 * (Math.PI / 180.0)) * Math.Cos(lat2 * (Math.PI / 180.0))
            * Math.Sin(dLon / 2.0) * Math.Sin(dLon / 2.0);
        double clampedA = Math.Clamp(a, 0.0, 1.0);
        double c = 2.0 * Math.Atan2(Math.Sqrt(clampedA), Math.Sqrt(1.0 - clampedA));
        return r * c;
    }

    private static double ComputeBearing(double lat1, double lon1, double lat2, double lon2)
    {
        double phi1 = lat1 * (Math.PI / 180.0);
        double phi2 = lat2 * (Math.PI / 180.0);
        double dLambda = (lon2 - lon1) * (Math.PI / 180.0);
        double y = Math.Sin(dLambda) * Math.Cos(phi2);
        double x = Math.Cos(phi1) * Math.Sin(phi2) - Math.Sin(phi1) * Math.Cos(phi2) * Math.Cos(dLambda);
        double theta = Math.Atan2(y, x);
        return ((theta * (180.0 / Math.PI)) + 360.0) % 360.0;
    }

    private sealed class VirtualCitizen
    {
        public int Id { get; init; }
        public BigInteger SecretKey { get; init; }
        public bool IsTransitRider { get; init; }
        public int TargetIndex { get; set; }
        public KinematicState State { get; set; }
        public double PhaseOffset { get; init; }
        public long LastSubmittedEpochBucket { get; set; }
    }

    private sealed class BusRouteState
    {
        public string VehicleId { get; init; } = string.Empty;
        public (double Lat, double Lon)[] Waypoints { get; init; } = Array.Empty<(double, double)>();
        public bool IsLoop { get; init; }
        public int SegmentIndex { get; set; }
        public double SegmentProgress { get; set; }
        public int Direction { get; set; }
        public double SpeedMetersPerSec { get; init; }
        public double DwellRemainingSeconds { get; set; }
        public double LastDwellSeconds { get; set; }
        public double CurrentLat { get; set; }
        public double CurrentLon { get; set; }
        public double Bearing { get; set; }
    }
}
