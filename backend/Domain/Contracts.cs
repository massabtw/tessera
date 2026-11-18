namespace Tessera.Api.Domain;

public enum KinematicState
{
    Idle = 0,
    Queueing = 1,
    Walking = 2,
    InTransit = 3
}

public record EcPointDto(string XHex, string YHex);

public record SchnorrProofDto(
    EcPointDto PublicKey,
    EcPointDto CommitmentR,
    string ChallengeHex,
    string ResponseZHex,
    string NullifierHash,
    long EpochBucket,
    EcPointDto? NullifierPoint = null,
    EcPointDto? CommitmentR2 = null);

public record TelemetryPacketDto(
    string HexId,
    string? TargetPoiId,
    string? TargetVehicleId,
    double NoisyLat,
    double NoisyLon,
    double[] AccelMagnitude64,
    double MagVariance,
    double[] RssiSamplesDbm,
    KinematicState ClientClassifiedState,
    SchnorrProofDto Proof);

public record GaitFeatures(
    double StepBandEnergy,
    double ChassisBandEnergy,
    double SpectralEntropy,
    double MicroStepDutyCycle,
    double[] Spectrum32);

public record QueueEstimate(
    double QueueLength,
    double WaitMinutes,
    double WaitP10,
    double WaitP90,
    double ServiceRatePerMin,
    double Confidence);

public record PoiStateDto(
    string Id,
    string Name,
    string Category,
    string HexId,
    double Lat,
    double Lon,
    int ServerCount,
    QueueEstimate CurrentEstimate,
    double RfDensity,
    double[] ForecastPlus5_10_15Min);

public record TransitVehicleStateDto(
    string VehicleId,
    string RouteId,
    string RouteName,
    string ColorHex,
    double Lat,
    double Lon,
    double Bearing,
    double OccupancyPercent,
    int EstimatedPassengers,
    int Capacity,
    double LastDwellSeconds);

public record HexCellStateDto(
    string HexId,
    double CenterLat,
    double CenterLon,
    double[][] BoundaryLatLon,
    double QueuePressure,
    double RfShadowDensity,
    double TransitDelayFactor,
    double ForecastPressure15m);

public record CryptoAuditSnapshotDto(
    long VerifiedProofsCount,
    long RejectedSybilCount,
    double AvgVerificationMs,
    double EpsilonBudget);

public record CityBootstrapDto(
    List<HexCellStateDto> HexCells,
    List<PoiStateDto> Pois,
    List<TransitVehicleStateDto> Vehicles,
    CryptoAuditSnapshotDto CryptoAudit);

public record ShockwaveRequestDto(
    string HexId,
    string ScenarioType,
    double Intensity);
