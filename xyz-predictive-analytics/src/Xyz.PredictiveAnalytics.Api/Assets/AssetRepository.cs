using Npgsql;
using Xyz.PredictiveAnalytics.Api.Infrastructure;

namespace Xyz.PredictiveAnalytics.Api.Assets;

public sealed record AssetSummaryDto(
    Guid Id,
    string Code,
    string Name,
    string? AssetType,
    string PlantCode,
    string PlantName,
    string Status,
    int Criticality,
    int SensorCount,
    long OpenAlarms,
    DateTimeOffset? LastReadingAt);

public sealed record SensorDto(
    Guid Id,
    string Tag,
    string Parameter,
    string? Unit,
    double? LowLimit,
    double? HighLimit,
    double? LatestValue,
    string? LatestQuality,
    DateTimeOffset? LatestAt);

public sealed record AssetDetailDto(AssetSummaryDto Asset, IReadOnlyList<SensorDto> Sensors);

public sealed record ReadingDto(DateTimeOffset Ts, double Value, string QualityCode);

public sealed record SensorReadingsDto(SensorDto Sensor, string AssetCode, IReadOnlyList<ReadingDto> Readings);

public interface IAssetRepository
{
    Task<IReadOnlyList<AssetSummaryDto>> ListAsync(Guid userId, Guid? assetId, CancellationToken cancellationToken);

    Task<AssetDetailDto?> GetAsync(Guid userId, Guid assetId, CancellationToken cancellationToken);

    Task<SensorReadingsDto?> GetReadingsAsync(
        Guid userId,
        Guid sensorId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int limit,
        CancellationToken cancellationToken);
}

public sealed class AssetRepository(NpgsqlDataSource dataSource) : IAssetRepository
{
    private const string SelectSensor = """
        SELECT s.id, s.tag, s.parameter, s.unit, s.low_limit, s.high_limit, a.code AS asset_code,
               latest.value AS latest_value, latest.quality_code AS latest_quality, latest.ts AS latest_at
        FROM industrial.sensors s
        JOIN industrial.assets a ON a.id = s.asset_id
        LEFT JOIN LATERAL (
            SELECT r.value, r.quality_code, r.ts
            FROM industrial.sensor_readings r
            WHERE r.sensor_id = s.id
            ORDER BY r.ts DESC
            LIMIT 1
        ) latest ON true
        WHERE a.plant_id IN (SELECT auth.visible_plants(@userId))
        """;

    public async Task<IReadOnlyList<AssetSummaryDto>> ListAsync(Guid userId, Guid? assetId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT a.id, a.code, a.name, a.asset_type, p.code AS plant_code, p.name AS plant_name, a.status, a.criticality,
                   (SELECT count(*)::int FROM industrial.sensors s WHERE s.asset_id = a.id) AS sensor_count,
                   (SELECT count(*) FROM industrial.alerts al
                    WHERE al.asset_id = a.id
                      AND al.status IN ('generated', 'notified', 'acknowledged', 'investigating')) AS open_alarms,
                   (SELECT max(r.ts) FROM industrial.sensor_readings r
                    JOIN industrial.sensors s ON s.id = r.sensor_id
                    WHERE s.asset_id = a.id) AS last_reading_at
            FROM industrial.assets a
            JOIN industrial.plants p ON p.id = a.plant_id
            WHERE a.plant_id IN (SELECT auth.visible_plants(@userId))
              AND (@assetId::uuid IS NULL OR a.id = @assetId)
            ORDER BY CASE a.status WHEN 'critical' THEN 0 WHEN 'warning' THEN 1 WHEN 'unknown' THEN 2 ELSE 3 END,
                     a.criticality DESC, p.code, a.code
            """);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("assetId", (object?)assetId ?? DBNull.Value);

        var assets = new List<AssetSummaryDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            assets.Add(new AssetSummaryDto(
                reader.Get<Guid>("id"),
                reader.Get<string>("code"),
                reader.Get<string>("name"),
                reader.GetNullableString("asset_type"),
                reader.Get<string>("plant_code"),
                reader.Get<string>("plant_name"),
                reader.Get<string>("status"),
                reader.Get<short>("criticality"),
                reader.Get<int>("sensor_count"),
                reader.Get<long>("open_alarms"),
                reader.GetNullable<DateTimeOffset>("last_reading_at")));
        }

        return assets;
    }

    public async Task<AssetDetailDto?> GetAsync(Guid userId, Guid assetId, CancellationToken cancellationToken)
    {
        var asset = (await ListAsync(userId, assetId, cancellationToken)).SingleOrDefault();
        if (asset is null)
        {
            return null;
        }

        await using var command = dataSource.CreateCommand($"{SelectSensor} AND s.asset_id = @assetId ORDER BY s.tag");
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("assetId", assetId);

        var sensors = new List<SensorDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sensors.Add(ReadSensor(reader));
        }

        return new AssetDetailDto(asset, sensors);
    }

    public async Task<SensorReadingsDto?> GetReadingsAsync(
        Guid userId,
        Guid sensorId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int limit,
        CancellationToken cancellationToken)
    {
        SensorDto sensor;
        string assetCode;
        await using (var find = dataSource.CreateCommand($"{SelectSensor} AND s.id = @sensorId"))
        {
            find.Parameters.AddWithValue("userId", userId);
            find.Parameters.AddWithValue("sensorId", sensorId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            sensor = ReadSensor(reader);
            assetCode = reader.Get<string>("asset_code");
        }

        // Without a range, show the window ending at the sensor's latest reading so imported history is visible.
        var end = to ?? sensor.LatestAt ?? DateTimeOffset.UtcNow;
        var start = from ?? end.AddDays(-7);

        await using var command = dataSource.CreateCommand("""
            SELECT ts, value, quality_code FROM (
                SELECT ts, value, quality_code
                FROM industrial.sensor_readings
                WHERE sensor_id = @sensorId AND ts BETWEEN @from AND @to
                ORDER BY ts DESC
                LIMIT @limit
            ) recent
            ORDER BY ts
            """);
        command.Parameters.AddWithValue("sensorId", sensorId);
        command.Parameters.AddWithValue("from", start.UtcDateTime);
        command.Parameters.AddWithValue("to", end.UtcDateTime);
        command.Parameters.AddWithValue("limit", limit);

        var readings = new List<ReadingDto>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                readings.Add(new ReadingDto(
                    reader.Get<DateTimeOffset>("ts"),
                    reader.Get<double>("value"),
                    reader.Get<string>("quality_code")));
            }
        }

        return new SensorReadingsDto(sensor, assetCode, readings);
    }

    private static SensorDto ReadSensor(NpgsqlDataReader reader) => new(
        reader.Get<Guid>("id"),
        reader.Get<string>("tag"),
        reader.Get<string>("parameter"),
        reader.GetNullableString("unit"),
        reader.GetNullable<double>("low_limit"),
        reader.GetNullable<double>("high_limit"),
        reader.GetNullable<double>("latest_value"),
        reader.GetNullableString("latest_quality"),
        reader.GetNullable<DateTimeOffset>("latest_at"));
}
