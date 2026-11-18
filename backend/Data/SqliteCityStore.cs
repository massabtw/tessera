using Dapper;
using Microsoft.Data.Sqlite;
using Tessera.Api.Domain;
using Tessera.Api.MathEngine;

namespace Tessera.Api.Data;

public record PoiHistoryPointDto(
    string TimestampUtc,
    double QueueLength,
    double WaitMinutes,
    double WaitP10,
    double WaitP90,
    double RfDensity);

public sealed class SqliteCityStore : IDisposable
{
    private readonly string _connectionString;
    private readonly bool _isInMemory;
    private readonly object _dbLock = new();
    private SqliteConnection? _inMemoryConnection;
    private int _snapshotWriteCount;
    private int _nullifierWriteCount;
    private bool _disposed;

    public SqliteCityStore(string dbPath = "tessera.db")
    {
        var resolvedPath = string.IsNullOrWhiteSpace(dbPath) ? "tessera.db" : dbPath;
        _isInMemory = resolvedPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase);

        if (!_isInMemory)
        {
            var directory = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = resolvedPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default
        };
        _connectionString = builder.ToString();

        if (_isInMemory)
        {
            _inMemoryConnection = new SqliteConnection(_connectionString);
            _inMemoryConnection.Open();
            _inMemoryConnection.Execute("PRAGMA busy_timeout = 5000;");
        }
    }

    private (SqliteConnection Connection, bool ShouldDispose) AcquireConnection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_isInMemory)
        {
            if (_inMemoryConnection is null)
            {
                _inMemoryConnection = new SqliteConnection(_connectionString);
                _inMemoryConnection.Open();
                _inMemoryConnection.Execute("PRAGMA busy_timeout = 5000;");
            }

            return (_inMemoryConnection, false);
        }

        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA busy_timeout = 5000;");
        return (connection, true);
    }

    public void Dispose()
    {
        lock (_dbLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_inMemoryConnection is not null)
            {
                _inMemoryConnection.Dispose();
                _inMemoryConnection = null;
            }

            if (!_isInMemory)
            {
                using var poolKey = new SqliteConnection(_connectionString);
                SqliteConnection.ClearPool(poolKey);
            }
        }
    }

    public void InitializeAndSeed()
    {
        lock (_dbLock)
        {
            var (conn, shouldDispose) = AcquireConnection();
            try
            {
                if (!_isInMemory)
                {
                    conn.Execute("PRAGMA journal_mode = WAL;");
                }

                conn.Execute("PRAGMA synchronous = NORMAL;");

                conn.Execute(@"
                    CREATE TABLE IF NOT EXISTS pois (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL,
                        category TEXT NOT NULL,
                        hex_id TEXT NOT NULL,
                        lat REAL NOT NULL,
                        lon REAL NOT NULL,
                        server_count INTEGER NOT NULL,
                        initial_queue_length REAL NOT NULL,
                        initial_wait_minutes REAL NOT NULL,
                        initial_service_rate REAL NOT NULL,
                        initial_rf_density REAL NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS telemetry_nullifiers (
                        nullifier_hash TEXT NOT NULL,
                        epoch_bucket INTEGER NOT NULL,
                        hex_id TEXT NOT NULL,
                        recorded_at_utc TEXT NOT NULL,
                        PRIMARY KEY (nullifier_hash, epoch_bucket)
                    );

                    CREATE INDEX IF NOT EXISTS idx_nullifiers_epoch
                        ON telemetry_nullifiers (epoch_bucket);

                    CREATE TABLE IF NOT EXISTS queue_snapshots (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        poi_id TEXT NOT NULL,
                        timestamp_utc TEXT NOT NULL,
                        queue_length REAL NOT NULL,
                        wait_minutes REAL NOT NULL,
                        wait_p10 REAL NOT NULL,
                        wait_p90 REAL NOT NULL,
                        rf_density REAL NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS idx_queue_snapshots_poi_id
                        ON queue_snapshots (poi_id, id DESC);
                ");

                var existingPoiCount = conn.ExecuteScalar<long>("SELECT COUNT(1) FROM pois;");
                if (existingPoiCount == 0)
                {
                    var seedPois = BuildSeedPois();
                    using var tx = conn.BeginTransaction();
                    conn.Execute(@"
                        INSERT INTO pois (
                            id, name, category, hex_id, lat, lon, server_count,
                            initial_queue_length, initial_wait_minutes, initial_service_rate, initial_rf_density
                        ) VALUES (
                            @Id, @Name, @Category, @HexId, @Lat, @Lon, @ServerCount,
                            @InitialQueueLength, @InitialWaitMinutes, @InitialServiceRate, @InitialRfDensity
                        );",
                        seedPois,
                        transaction: tx);
                    tx.Commit();
                }

                var snapshotCount = conn.ExecuteScalar<long>("SELECT COUNT(1) FROM queue_snapshots;");
                if (snapshotCount == 0)
                {
                    var initialPois = LoadPoisInternal(conn);
                    SaveQueueSnapshotsInternal(conn, initialPois);
                }
            }
            finally
            {
                if (shouldDispose)
                {
                    conn.Dispose();
                }
            }
        }
    }

    public IReadOnlyList<PoiStateDto> LoadPois()
    {
        lock (_dbLock)
        {
            var (conn, shouldDispose) = AcquireConnection();
            try
            {
                return LoadPoisInternal(conn);
            }
            finally
            {
                if (shouldDispose)
                {
                    conn.Dispose();
                }
            }
        }
    }

    public IReadOnlyList<TransitVehicleStateDto> LoadInitialVehicles()
    {
        return new List<TransitVehicleStateDto>
        {
            new(
                VehicleId: "BUS-L203-01",
                RouteId: "L203",
                RouteName: "Biarticulado Santa Cândida/Capão Raso",
                ColorHex: "#EF4444",
                Lat: -25.4125,
                Lon: -49.2630,
                Bearing: 195.0,
                OccupancyPercent: 64.0,
                EstimatedPassengers: 160,
                Capacity: 250,
                LastDwellSeconds: 12.0),
            new(
                VehicleId: "BUS-L203-02",
                RouteId: "L203",
                RouteName: "Biarticulado Santa Cândida/Capão Raso",
                ColorHex: "#EF4444",
                Lat: -25.4352,
                Lon: -49.2742,
                Bearing: 15.0,
                OccupancyPercent: 72.0,
                EstimatedPassengers: 180,
                Capacity: 250,
                LastDwellSeconds: 14.5),
            new(
                VehicleId: "BUS-L500-01",
                RouteId: "L500",
                RouteName: "Ligeirão Boqueirão",
                ColorHex: "#3B82F6",
                Lat: -25.4322,
                Lon: -49.2665,
                Bearing: 142.0,
                OccupancyPercent: 58.0,
                EstimatedPassengers: 104,
                Capacity: 180,
                LastDwellSeconds: 10.5),
            new(
                VehicleId: "BUS-L500-02",
                RouteId: "L500",
                RouteName: "Ligeirão Boqueirão",
                ColorHex: "#3B82F6",
                Lat: -25.4412,
                Lon: -49.2602,
                Bearing: 322.0,
                OccupancyPercent: 51.0,
                EstimatedPassengers: 92,
                Capacity: 180,
                LastDwellSeconds: 9.0),
            new(
                VehicleId: "BUS-L607-01",
                RouteId: "L607",
                RouteName: "Biarticulado Pinheirinho",
                ColorHex: "#F59E0B",
                Lat: -25.4352,
                Lon: -49.2742,
                Bearing: 235.0,
                OccupancyPercent: 68.0,
                EstimatedPassengers: 170,
                Capacity: 250,
                LastDwellSeconds: 13.0),
            new(
                VehicleId: "BUS-L607-02",
                RouteId: "L607",
                RouteName: "Biarticulado Pinheirinho",
                ColorHex: "#F59E0B",
                Lat: -25.4425,
                Lon: -49.2845,
                Bearing: 55.0,
                OccupancyPercent: 54.0,
                EstimatedPassengers: 135,
                Capacity: 250,
                LastDwellSeconds: 11.0),
            new(
                VehicleId: "BUS-L020-01",
                RouteId: "L020",
                RouteName: "Inter 2",
                ColorHex: "#10B981",
                Lat: -25.4215,
                Lon: -49.2735,
                Bearing: 90.0,
                OccupancyPercent: 48.0,
                EstimatedPassengers: 77,
                Capacity: 160,
                LastDwellSeconds: 8.5),
            new(
                VehicleId: "BUS-L020-02",
                RouteId: "L020",
                RouteName: "Inter 2",
                ColorHex: "#10B981",
                Lat: -25.4366,
                Lon: -49.2577,
                Bearing: 260.0,
                OccupancyPercent: 61.0,
                EstimatedPassengers: 98,
                Capacity: 160,
                LastDwellSeconds: 11.5)
        };
    }

    public bool TryRecordNullifier(string nullifierHash, long epochBucket, string hexId)
    {
        if (string.IsNullOrWhiteSpace(nullifierHash) || string.IsNullOrWhiteSpace(hexId))
        {
            return false;
        }

        lock (_dbLock)
        {
            var (conn, shouldDispose) = AcquireConnection();
            try
            {
                var inserted = conn.Execute(@"
                    INSERT OR IGNORE INTO telemetry_nullifiers (
                        nullifier_hash, epoch_bucket, hex_id, recorded_at_utc
                    ) VALUES (
                        @NullifierHash, @EpochBucket, @HexId, @RecordedAtUtc
                    );",
                    new
                    {
                        NullifierHash = nullifierHash.Trim().ToLowerInvariant(),
                        EpochBucket = epochBucket,
                        HexId = hexId,
                        RecordedAtUtc = DateTime.UtcNow.ToString("O")
                    });

                if (inserted > 0 && ++_nullifierWriteCount % 500 == 0 && epochBucket > 1440)
                {
                    conn.Execute(
                        "DELETE FROM telemetry_nullifiers WHERE epoch_bucket < @CutoffEpoch;",
                        new { CutoffEpoch = epochBucket - 1440 });
                }

                return inserted > 0;
            }
            finally
            {
                if (shouldDispose)
                {
                    conn.Dispose();
                }
            }
        }
    }

    public void SaveQueueSnapshots(IEnumerable<PoiStateDto> pois)
    {
        if (pois is null)
        {
            return;
        }

        var poiList = pois as IReadOnlyList<PoiStateDto> ?? pois.ToList();
        if (poiList.Count == 0)
        {
            return;
        }

        lock (_dbLock)
        {
            var (conn, shouldDispose) = AcquireConnection();
            try
            {
                SaveQueueSnapshotsInternal(conn, poiList);
                if (++_snapshotWriteCount % 20 == 0)
                {
                    // Retain at most the newest 500 snapshots per POI to bound DB growth.
                    conn.Execute(@"
                        DELETE FROM queue_snapshots
                        WHERE id IN (
                            SELECT id FROM (
                                SELECT id, ROW_NUMBER() OVER (PARTITION BY poi_id ORDER BY id DESC) AS rn
                                FROM queue_snapshots
                            ) ranked
                            WHERE ranked.rn > 500
                        );");
                }
            }
            finally
            {
                if (shouldDispose)
                {
                    conn.Dispose();
                }
            }
        }
    }

    public bool PoiExists(string poiId)
    {
        if (string.IsNullOrWhiteSpace(poiId))
        {
            return false;
        }

        lock (_dbLock)
        {
            var (conn, shouldDispose) = AcquireConnection();
            try
            {
                var found = conn.ExecuteScalar<long>(
                    "SELECT COUNT(1) FROM pois WHERE id = @PoiId;",
                    new { PoiId = poiId.Trim() });
                return found > 0;
            }
            finally
            {
                if (shouldDispose)
                {
                    conn.Dispose();
                }
            }
        }
    }

    public IReadOnlyList<PoiHistoryPointDto> GetPoiHistory(string poiId, int limit = 60)
    {
        if (string.IsNullOrWhiteSpace(poiId))
        {
            return Array.Empty<PoiHistoryPointDto>();
        }

        var clampedLimit = Math.Clamp(limit, 1, 500);
        lock (_dbLock)
        {
            var (conn, shouldDispose) = AcquireConnection();
            try
            {
                var rows = conn.Query<HistoryRow>(@"
                    SELECT
                        timestamp_utc AS TimestampUtc,
                        queue_length AS QueueLength,
                        wait_minutes AS WaitMinutes,
                        wait_p10 AS WaitP10,
                        wait_p90 AS WaitP90,
                        rf_density AS RfDensity
                    FROM queue_snapshots
                    WHERE poi_id = @PoiId
                    ORDER BY id DESC
                    LIMIT @Limit;",
                    new { PoiId = poiId.Trim(), Limit = clampedLimit }).ToList();

                rows.Reverse();
                return rows
                    .Select(r => new PoiHistoryPointDto(
                        r.TimestampUtc,
                        r.QueueLength,
                        r.WaitMinutes,
                        r.WaitP10,
                        r.WaitP90,
                        r.RfDensity))
                    .ToList();
            }
            finally
            {
                if (shouldDispose)
                {
                    conn.Dispose();
                }
            }
        }
    }

    private static IReadOnlyList<PoiStateDto> LoadPoisInternal(SqliteConnection conn)
    {
        var rows = conn.Query<PoiRow>(@"
            SELECT
                id AS Id,
                name AS Name,
                category AS Category,
                hex_id AS HexId,
                lat AS Lat,
                lon AS Lon,
                server_count AS ServerCount,
                initial_queue_length AS InitialQueueLength,
                initial_wait_minutes AS InitialWaitMinutes,
                initial_service_rate AS InitialServiceRate,
                initial_rf_density AS InitialRfDensity
            FROM pois
            ORDER BY name;").ToList();

        var result = new List<PoiStateDto>(rows.Count);
        foreach (var row in rows)
        {
            var hexId = GeoHexGrid.LatLonToHexId(row.Lat, row.Lon);
            var waitMin = Math.Max(0.5, row.InitialWaitMinutes);
            var p10 = Math.Round(waitMin * 0.72, 2);
            var p90 = Math.Round(waitMin * 1.38, 2);
            var estimate = new QueueEstimate(
                QueueLength: row.InitialQueueLength,
                WaitMinutes: waitMin,
                WaitP10: p10,
                WaitP90: p90,
                ServiceRatePerMin: row.InitialServiceRate,
                Confidence: 0.82);

            result.Add(new PoiStateDto(
                Id: row.Id,
                Name: row.Name,
                Category: row.Category,
                HexId: hexId,
                Lat: row.Lat,
                Lon: row.Lon,
                ServerCount: row.ServerCount,
                CurrentEstimate: estimate,
                RfDensity: row.InitialRfDensity,
                ForecastPlus5_10_15Min: new[]
                {
                    Math.Round(waitMin * 1.03, 2),
                    Math.Round(waitMin * 1.06, 2),
                    Math.Round(waitMin * 1.08, 2)
                }));
        }

        return result;
    }

    private static void SaveQueueSnapshotsInternal(SqliteConnection conn, IReadOnlyList<PoiStateDto> pois)
    {
        var nowUtc = DateTime.UtcNow.ToString("O");
        var snapshotRows = pois.Select(p => new
        {
            PoiId = p.Id,
            TimestampUtc = nowUtc,
            QueueLength = p.CurrentEstimate.QueueLength,
            WaitMinutes = p.CurrentEstimate.WaitMinutes,
            WaitP10 = p.CurrentEstimate.WaitP10,
            WaitP90 = p.CurrentEstimate.WaitP90,
            RfDensity = p.RfDensity
        }).ToList();

        using var tx = conn.BeginTransaction();
        conn.Execute(@"
            INSERT INTO queue_snapshots (
                poi_id, timestamp_utc, queue_length, wait_minutes, wait_p10, wait_p90, rf_density
            ) VALUES (
                @PoiId, @TimestampUtc, @QueueLength, @WaitMinutes, @WaitP10, @WaitP90, @RfDensity
            );",
            snapshotRows,
            transaction: tx);
        tx.Commit();
    }

    private static List<PoiRow> BuildSeedPois()
    {
        var definitions = new (string Id, string Name, string Category, double Lat, double Lon, int Servers, double Queue, double Rate, double Rf)[]
        {
            ("poi-hosp-cajuru", "Hospital Cajuru", "Hospital", -25.4358, -49.2535, 6, 16.0, 1.1, 0.64),
            ("poi-upa-matriz", "UPA Matriz", "Hospital", -25.4375, -49.2712, 5, 22.0, 1.0, 0.74),
            ("poi-hc-ufpr", "Hospital de Clínicas UFPR", "Hospital", -25.4216, -49.2618, 8, 24.0, 1.2, 0.76),
            ("poi-pequeno-principe", "Hospital Pequeno Príncipe", "Hospital", -25.4378, -49.2804, 6, 18.0, 1.1, 0.67),
            ("poi-evangelico", "Hospital Evangélico Mackenzie", "Hospital", -25.4302, -49.2896, 6, 15.0, 1.15, 0.61),
            ("poi-condor-agua-verde", "Supermercado Condor Água Verde", "Supermercado", -25.4445, -49.2825, 10, 19.0, 2.3, 0.58),
            ("poi-festval-batel", "Festval Batel", "Supermercado", -25.4388, -49.2872, 8, 14.0, 2.2, 0.54),
            ("poi-mercado-municipal", "Mercado Municipal de Curitiba", "Mercado", -25.4366, -49.2577, 12, 26.0, 2.6, 0.72),
            ("poi-cartorio-central", "Cartório Central 1º Ofício", "Cartório", -25.4292, -49.2705, 4, 13.0, 0.9, 0.59),
            ("poi-cartorio-portao", "Cartório Portão", "Cartório", -25.4435, -49.2855, 4, 11.0, 0.95, 0.52),
            ("poi-rua-cidadania-matriz", "Rua da Cidadania Matriz", "Serviço Público", -25.4356, -49.2738, 7, 21.0, 1.4, 0.71),
            ("poi-term-guadalupe", "Terminal Guadalupe", "Terminal", -25.4322, -49.2665, 8, 34.0, 3.8, 0.82),
            ("poi-term-cabral", "Terminal Cabral", "Terminal", -25.4125, -49.2630, 8, 29.0, 3.5, 0.78),
            ("poi-est-rui-barbosa", "Estação Tubo Praça Rui Barbosa", "Estação Tubo", -25.4352, -49.2742, 4, 18.0, 3.4, 0.75),
            ("poi-est-osorio", "Estação Tubo Praça Osório", "Estação Tubo", -25.4320, -49.2768, 4, 15.0, 3.2, 0.69),
            ("poi-shopping-mueller", "Shopping Mueller", "Shopping", -25.4235, -49.2708, 14, 28.0, 3.1, 0.73),
            ("poi-correios-centro", "Agência Correios Centro", "Correios", -25.4288, -49.2678, 5, 14.0, 1.3, 0.57),
            ("poi-detran-matriz", "Detran PR Matriz", "Serviço Público", -25.4208, -49.2562, 6, 20.0, 1.25, 0.66)
        };

        return definitions.Select(d =>
        {
            var waitMinutes = Math.Round(d.Queue / Math.Max(0.5, d.Servers * d.Rate), 2);
            return new PoiRow
            {
                Id = d.Id,
                Name = d.Name,
                Category = d.Category,
                HexId = GeoHexGrid.LatLonToHexId(d.Lat, d.Lon),
                Lat = d.Lat,
                Lon = d.Lon,
                ServerCount = d.Servers,
                InitialQueueLength = d.Queue,
                InitialWaitMinutes = waitMinutes,
                InitialServiceRate = d.Rate,
                InitialRfDensity = d.Rf
            };
        }).ToList();
    }

    private sealed class PoiRow
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string HexId { get; set; } = string.Empty;
        public double Lat { get; set; }
        public double Lon { get; set; }
        public int ServerCount { get; set; }
        public double InitialQueueLength { get; set; }
        public double InitialWaitMinutes { get; set; }
        public double InitialServiceRate { get; set; }
        public double InitialRfDensity { get; set; }
    }

    private sealed class HistoryRow
    {
        public string TimestampUtc { get; set; } = string.Empty;
        public double QueueLength { get; set; }
        public double WaitMinutes { get; set; }
        public double WaitP10 { get; set; }
        public double WaitP90 { get; set; }
        public double RfDensity { get; set; }
    }
}
