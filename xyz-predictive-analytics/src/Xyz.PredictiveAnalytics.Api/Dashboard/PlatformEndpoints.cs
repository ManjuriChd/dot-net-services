using Npgsql;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Api.Dashboard;

public sealed record FleetOverviewDto(
    double? Availability,
    double? MtbfHours,
    double? MttrHours,
    double DowntimeHours,
    long OpenAlerts,
    IReadOnlyDictionary<string, long> AlertAge,
    IReadOnlyList<TypeHealthDto> AssetHealthByType);

public sealed record TypeHealthDto(string AssetType, long Count, long Healthy, long Warning, long Critical, long Unknown);

public sealed record ConnectorDto(string Source, string State, double? LatencyMs, DateTimeOffset? LastSeenAt);

public sealed record DriftRowDto(string AssetCode, string SensorTag, double BaselineMean, double RecentMean, double Drift);

public sealed record AuditRowDto(long Id, string? Email, string Action, string? Entity, string? EntityId, DateTimeOffset CreatedAt);

public static class PlatformEndpoints
{
    public static IEndpointRouteBuilder MapPlatformEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/dashboard/overview", GetOverviewAsync)
            .RequireAuthorization(Policies.ManagerOrAdmin)
            .WithTags("Dashboard")
            .WithSummary("Manager fleet overview: availability, MTBF, MTTR, downtime, and alert age.");

        var admin = app.MapGroup("/api/admin").WithTags("Admin").RequireAuthorization(Policies.AdminOnly);
        admin.MapGet("/connectors", GetConnectorsAsync)
            .WithSummary("Historian and CSV importer status.");
        admin.MapGet("/model-drift", GetDriftAsync)
            .WithSummary("Sensors whose recent mean moved away from the earlier baseline.");
        admin.MapGet("/audit", GetAuditAsync)
            .WithSummary("Recent audit events.");

        return app;
    }

    private static async Task<IResult> GetOverviewAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT
                (SELECT count(*) FROM industrial.assets) AS assets,
                (SELECT count(*) FROM industrial.assets WHERE status = 'healthy') AS healthy,
                (SELECT count(*) FROM industrial.alerts WHERE status IN ('generated', 'notified', 'acknowledged', 'investigating')) AS open_alerts,
                (SELECT avg(extract(epoch FROM (resolved_at - created_at)) / 3600.0)
                   FROM industrial.alerts
                  WHERE resolved_at IS NOT NULL) AS mttr_hours,
                (SELECT coalesce(sum(extract(epoch FROM (coalesce(resolved_at, now()) - created_at)) / 3600.0), 0)
                   FROM industrial.alerts
                  WHERE severity = 'critical') AS downtime_hours,
                (SELECT min(created_at) FROM industrial.alerts) AS first_alert,
                (SELECT count(*) FROM industrial.alerts) AS alert_count
            """);

        long assets = 0, healthy = 0, openAlerts = 0, alertCount = 0;
        double? mttr = null;
        double downtime = 0;
        DateTimeOffset? firstAlert = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            assets = reader.GetInt64(0);
            healthy = reader.GetInt64(1);
            openAlerts = reader.GetInt64(2);
            mttr = reader.IsDBNull(3) ? null : reader.GetDouble(3);
            downtime = reader.GetDouble(4);
            firstAlert = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5);
            alertCount = reader.GetInt64(6);
        }

        double? availability = assets == 0 ? null : (double)healthy / assets;
        double? mtbf = null;
        if (firstAlert is { } start && alertCount > 0)
        {
            var hours = Math.Max((DateTimeOffset.UtcNow - start).TotalHours, 1);
            mtbf = hours / alertCount;
        }

        var ages = new Dictionary<string, long>
        {
            ["0-2d"] = 0, ["3-7d"] = 0, ["8-14d"] = 0, ["15-30d"] = 0, [">30d"] = 0
        };
        await using (var ageCommand = dataSource.CreateCommand("""
            SELECT CASE
                WHEN created_at >= now() - interval '2 days' THEN '0-2d'
                WHEN created_at >= now() - interval '7 days' THEN '3-7d'
                WHEN created_at >= now() - interval '14 days' THEN '8-14d'
                WHEN created_at >= now() - interval '30 days' THEN '15-30d'
                ELSE '>30d'
            END AS bucket, count(*)
            FROM industrial.alerts
            WHERE status IN ('generated', 'notified', 'acknowledged', 'investigating')
            GROUP BY 1
            """))
        await using (var reader = await ageCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                ages[reader.GetString(0)] = reader.GetInt64(1);
            }
        }

        var types = new List<TypeHealthDto>();
        await using (var typeCommand = dataSource.CreateCommand("""
            SELECT coalesce(nullif(asset_type, ''), 'unknown'),
                   count(*),
                   count(*) FILTER (WHERE status = 'healthy'),
                   count(*) FILTER (WHERE status = 'warning'),
                   count(*) FILTER (WHERE status = 'critical'),
                   count(*) FILTER (WHERE status = 'unknown')
            FROM industrial.assets
            GROUP BY 1
            ORDER BY 1
            """))
        await using (var reader = await typeCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                types.Add(new TypeHealthDto(
                    reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5)));
            }
        }

        return Results.Ok(new FleetOverviewDto(availability, mtbf, mttr, downtime, openAlerts, ages, types));
    }

    private static async Task<IResult> GetConnectorsAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        DateTimeOffset? lastReading = null;
        await using (var command = dataSource.CreateCommand("SELECT max(ts) FROM industrial.sensor_readings"))
        {
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is DateTimeOffset stamp)
            {
                lastReading = stamp;
            }
            else if (value is DateTime date)
            {
                lastReading = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc));
            }
        }

        var latency = (DateTimeOffset.UtcNow - started).TotalMilliseconds;
        var stale = lastReading is null || lastReading < DateTimeOffset.UtcNow.AddHours(-24);
        return Results.Ok(new[]
        {
            new ConnectorDto("PostgreSQL", "Online", latency, DateTimeOffset.UtcNow),
            new ConnectorDto("CSV Importer", "Ready", null, null),
            new ConnectorDto("Sensor feed", stale ? "Stale" : "Online", null, lastReading)
        });
    }

    private static async Task<IResult> GetDriftAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            WITH ranked AS (
                SELECT s.id, a.code AS asset_code, s.tag,
                       r.value, r.ts,
                       ntile(2) OVER (PARTITION BY s.id ORDER BY r.ts) AS half
                FROM industrial.sensor_readings r
                JOIN industrial.sensors s ON s.id = r.sensor_id
                JOIN industrial.assets a ON a.id = s.asset_id
                WHERE r.quality_code = 'good'
            )
            SELECT asset_code, tag,
                   avg(value) FILTER (WHERE half = 1) AS baseline,
                   avg(value) FILTER (WHERE half = 2) AS recent
            FROM ranked
            GROUP BY asset_code, tag
            HAVING avg(value) FILTER (WHERE half = 1) IS NOT NULL
               AND avg(value) FILTER (WHERE half = 2) IS NOT NULL
            ORDER BY abs(avg(value) FILTER (WHERE half = 2) - avg(value) FILTER (WHERE half = 1)) DESC
            LIMIT 20
            """);
        var rows = new List<DriftRowDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var baseline = reader.GetDouble(2);
            var recent = reader.GetDouble(3);
            rows.Add(new DriftRowDto(reader.GetString(0), reader.GetString(1), baseline, recent, recent - baseline));
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> GetAuditAsync(NpgsqlDataSource dataSource, int? limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT l.id, u.email, l.action, l.entity, l.entity_id, l.created_at
            FROM industrial.audit_logs l
            LEFT JOIN auth.users u ON u.id = l.user_id
            ORDER BY l.created_at DESC
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("limit", Math.Clamp(limit ?? 50, 1, 200));
        var rows = new List<AuditRowDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new AuditRowDto(
                reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return Results.Ok(rows);
    }
}
