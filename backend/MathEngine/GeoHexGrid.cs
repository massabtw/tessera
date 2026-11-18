using Tessera.Api.Domain;

namespace Tessera.Api.MathEngine;

/// <summary>
/// Provides a deterministic 37-cell geodesic hexagonal grid (center + 3 axial rings)
/// centered over Curitiba, Brazil (-25.4284, -49.2733) with ~450m circumradius per cell.
/// </summary>
public static class GeoHexGrid
{
    public const double CenterLat = -25.4284;
    public const double CenterLon = -49.2733;
    public const double HexRadiusMeters = 450.0;

    private const int RingCount = 3;
    private const double EarthRadiusMeters = 6371000.0;
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;

    private static readonly double CosCenterLat = Math.Cos(CenterLat * DegToRad);
    private static readonly (int Dq, int Dr)[] AxialDirections =
    {
        (1, 0),
        (1, -1),
        (0, -1),
        (-1, 0),
        (-1, 1),
        (0, 1)
    };

    private sealed record HexCellGeometry(
        string HexId,
        int Q,
        int R,
        double Lat,
        double Lon,
        double[][] BoundaryLatLon,
        IReadOnlyList<string> Neighbors);

    private static readonly List<HexCellGeometry> OrderedCells;
    private static readonly Dictionary<string, HexCellGeometry> CellsById;

    static GeoHexGrid()
    {
        var coords = new List<(int Q, int R)>(37);
        var coordToId = new Dictionary<(int Q, int R), string>(37);

        for (int q = -RingCount; q <= RingCount; q++)
        {
            int rMin = Math.Max(-RingCount, -q - RingCount);
            int rMax = Math.Min(RingCount, -q + RingCount);
            for (int r = rMin; r <= rMax; r++)
            {
                coords.Add((q, r));
                coordToId[(q, r)] = FormatHexId(q, r);
            }
        }

        OrderedCells = new List<HexCellGeometry>(coords.Count);
        CellsById = new Dictionary<string, HexCellGeometry>(coords.Count, StringComparer.Ordinal);

        double sqrt3 = Math.Sqrt(3.0);

        foreach ((int q, int r) in coords)
        {
            string hexId = coordToId[(q, r)];

            // Pointy-top axial projection on the local tangent plane in meters.
            double eastMeters = HexRadiusMeters * sqrt3 * (q + r * 0.5);
            double northMeters = HexRadiusMeters * 1.5 * r;
            (double lat, double lon) = MetersOffsetToLatLon(eastMeters, northMeters);

            var boundary = new double[6][];
            for (int k = 0; k < 6; k++)
            {
                // Counter-clockwise vertices at 30, 90, 150, 210, 270, 330 degrees.
                double angleRad = (Math.PI / 6.0) + k * (Math.PI / 3.0);
                double vx = eastMeters + HexRadiusMeters * Math.Cos(angleRad);
                double vy = northMeters + HexRadiusMeters * Math.Sin(angleRad);
                (double vLat, double vLon) = MetersOffsetToLatLon(vx, vy);
                boundary[k] = new[] { vLat, vLon };
            }

            var neighbors = new List<string>(6);
            foreach ((int dq, int dr) in AxialDirections)
            {
                if (coordToId.TryGetValue((q + dq, r + dr), out string? neighborId))
                {
                    neighbors.Add(neighborId);
                }
            }

            var geom = new HexCellGeometry(hexId, q, r, lat, lon, boundary, neighbors.AsReadOnly());
            OrderedCells.Add(geom);
            CellsById[hexId] = geom;
        }
    }

    /// <summary>
    /// Generates all 37 geodesic hex cells for the Curitiba urban digital twin.
    /// </summary>
    public static List<HexCellStateDto> GenerateCityGrid()
    {
        var result = new List<HexCellStateDto>(OrderedCells.Count);
        foreach (HexCellGeometry cell in OrderedCells)
        {
            var boundaryCopy = new double[6][];
            for (int i = 0; i < 6; i++)
            {
                boundaryCopy[i] = new[] { cell.BoundaryLatLon[i][0], cell.BoundaryLatLon[i][1] };
            }

            result.Add(new HexCellStateDto(
                HexId: cell.HexId,
                CenterLat: cell.Lat,
                CenterLon: cell.Lon,
                BoundaryLatLon: boundaryCopy,
                QueuePressure: 0.0,
                RfShadowDensity: 0.0,
                TransitDelayFactor: 0.0,
                ForecastPressure15m: 0.0));
        }

        return result;
    }

    /// <summary>
    /// Maps any WGS-84 coordinate to the closest hex center among the 37 grid cells.
    /// </summary>
    public static string LatLonToHexId(double lat, double lon)
    {
        if (!double.IsFinite(lat) || !double.IsFinite(lon))
        {
            return "HEX-0-0";
        }

        double latRad = lat * DegToRad;
        double lonRad = lon * DegToRad;

        string bestHexId = OrderedCells[0].HexId;
        double bestHaversine = double.PositiveInfinity;

        foreach (HexCellGeometry cell in OrderedCells)
        {
            double cLatRad = cell.Lat * DegToRad;
            double cLonRad = cell.Lon * DegToRad;
            double dLat = cLatRad - latRad;
            double dLon = cLonRad - lonRad;

            double sinHalfLat = Math.Sin(dLat * 0.5);
            double sinHalfLon = Math.Sin(dLon * 0.5);
            double h = sinHalfLat * sinHalfLat +
                       Math.Cos(latRad) * Math.Cos(cLatRad) * sinHalfLon * sinHalfLon;

            if (h < bestHaversine)
            {
                bestHaversine = h;
                bestHexId = cell.HexId;
            }
        }

        return bestHexId;
    }

    /// <summary>
    /// Returns up to 6 adjacent hex IDs within the 37-hex grid for the given hex ID.
    /// </summary>
    public static IReadOnlyList<string> GetNeighbors(string hexId)
    {
        if (string.IsNullOrWhiteSpace(hexId))
        {
            return Array.Empty<string>();
        }

        return CellsById.TryGetValue(hexId, out HexCellGeometry? cell)
            ? cell.Neighbors
            : Array.Empty<string>();
    }

    private static string FormatHexId(int q, int r) => $"HEX-{q}-{r}";

    private static (double Lat, double Lon) MetersOffsetToLatLon(double eastMeters, double northMeters)
    {
        double lat = CenterLat + (northMeters / EarthRadiusMeters) * RadToDeg;
        double lon = CenterLon + (eastMeters / (EarthRadiusMeters * CosCenterLat)) * RadToDeg;
        return (lat, lon);
    }
}
