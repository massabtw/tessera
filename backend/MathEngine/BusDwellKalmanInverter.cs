namespace Tessera.Api.MathEngine;

/// <summary>
/// 1D Kalman filter fusing bus door dwell-time inversion, onboard InTransit telemetry count,
/// and RF shadow crowd density to estimate onboard passenger count and occupancy percent.
/// </summary>
public sealed class BusDwellKalmanInverter
{
    private const double NominalPenetration = 0.22;
    private const double ProcessNoiseQ = 12.0;

    private readonly object _sync = new();
    private readonly int _defaultCapacity;

    private double _estimatedPassengers;
    private double _errorCovariance;

    public BusDwellKalmanInverter(int capacity = 160, double initialPassengers = 32.0)
    {
        _defaultCapacity = capacity > 0 ? capacity : 160;
        _estimatedPassengers = Math.Clamp(
            double.IsFinite(initialPassengers) ? initialPassengers : 32.0,
            0.0,
            _defaultCapacity * 1.30);
        _errorCovariance = 100.0;
    }

    /// <summary>
    /// Runs a 1D Kalman predict-update cycle fusing dwell inversion B_hat, telemetry count, and RF density.
    /// </summary>
    public (double OccupancyPercent, int EstimatedPassengers) Update(
        double dwellSeconds,
        int inTransitTelemetryCount,
        double rfDensity,
        int capacity)
    {
        lock (_sync)
        {
            int cap = capacity > 0 ? capacity : _defaultCapacity;
            double maxPassengers = cap * 1.30;

            double cleanDwell = double.IsFinite(dwellSeconds) ? Math.Max(0.0, dwellSeconds) : 0.0;
            int cleanTelemetry = Math.Max(0, inTransitTelemetryCount);
            double cleanRf = double.IsFinite(rfDensity) ? Math.Clamp(rfDensity, 0.0, 1.0) : 0.25;

            // Dwell-time inversion: boarding/alighting exchange load signal.
            double bHat = Math.Max(0.0, (cleanDwell - 4.5) / 2.6);

            // Predict step (random walk on onboard passenger load).
            _estimatedPassengers = Math.Clamp(_estimatedPassengers, 0.0, maxPassengers);
            _errorCovariance += ProcessNoiseQ;

            // 1. Measurement update from active InTransit telemetry scaled by penetration.
            double zTelemetry = Math.Min(maxPassengers, cleanTelemetry / NominalPenetration);
            double rTelemetry = cleanTelemetry > 0 ? 55.0 : 380.0;
            ApplyKalmanMeasurement(zTelemetry, rTelemetry);

            // 2. Measurement update from RF multipath shadow density inside cabin.
            double zRf = Math.Min(maxPassengers, cleanRf * cap * 1.05);
            const double rRf = 130.0;
            ApplyKalmanMeasurement(zRf, rRf);

            // 3. Measurement update from dwell-time inversion when stopped at station (dwell > 4.5s).
            if (bHat > 0.0)
            {
                double zDwell = Math.Min(maxPassengers, bHat * (cap / 11.0));
                const double rDwell = 85.0;
                ApplyKalmanMeasurement(zDwell, rDwell);
            }

            _estimatedPassengers = Math.Clamp(_estimatedPassengers, 0.0, maxPassengers);
            int estimatedCount = (int)Math.Clamp(Math.Round(_estimatedPassengers), 0.0, int.MaxValue);
            double occupancyPercent = Math.Clamp((_estimatedPassengers / cap) * 100.0, 0.0, 130.0);

            return (Math.Round(occupancyPercent, 2), estimatedCount);
        }
    }

    private void ApplyKalmanMeasurement(double z, double measurementVarianceR)
    {
        double gain = _errorCovariance / (_errorCovariance + measurementVarianceR);
        _estimatedPassengers += gain * (z - _estimatedPassengers);
        _errorCovariance = Math.Max(1.0, (1.0 - gain) * _errorCovariance);
    }
}
