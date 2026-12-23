using System.Security.Claims;
using Npgsql;
using Xyz.PredictiveAnalytics.Api.Alerts;
using Xyz.PredictiveAnalytics.Api.Assets;
using Xyz.PredictiveAnalytics.Api.Auth;
using Xyz.PredictiveAnalytics.Api.DataImport;
using Xyz.PredictiveAnalytics.Api.Messaging;

namespace Xyz.PredictiveAnalytics.Api.Dashboard;

public sealed record AssetHealthDto(long Healthy, long Warning, long Critical, long Unknown);

public sealed record DataTotalsDto(long Plants, long Assets, long Sensors, long Readings);

public sealed record DataQualityDto(long Good, long Bad, long Uncertain, DateTimeOffset? FirstReadingAt, DateTimeOffset? LastReadingAt);

public sealed record AdminSummaryDto(
    bool HasData,
    DataTotalsDto Totals,
    AssetHealthDto AssetHealth,
    DataQualityDto DataQuality,
    IReadOnlyDictionary<string, long> UsersByRole,
    ImportJob? LastSuccessfulImport,
    IReadOnlyList<ImportJob> RecentImports);

public sealed record OpenAlarmCountsDto(long Critical, long Warning, long Info);

public sealed record OpsSummaryDto(
    bool HasData,
    AssetHealthDto AssetHealth,
    OpenAlarmCountsDto OpenAlarms,
    long UnreadMessages,
    IReadOnlyList<AssetSummaryDto> Assets,
    IReadOnlyList<AlertDto> RecentAlarms);

public static class DashboardEndpoints
{
    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/dashboard").WithTags("Dashboard").RequireAuthorization(Policies.RequireAnyUser);

        group.MapGet("/admin-summary", GetAdminSummaryAsync)
            .RequireAuthorization(Policies.AdminOnly)
            .WithSummary("Admin dashboard: data volume, quality, import history and users. Admin only.");

        group.MapGet("/ops-summary", GetOpsSummaryAsync)
            .WithSummary("Operations dashboard for every role: asset health and open alarms on plants you can see.");

        return app;
    }

    private static async Task<IResult> GetAdminSummaryAsync(
        NpgsqlDataSource dataSource,
        IImportRepository imports,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT
                (SELECT count(*) FROM industrial.plants) AS plants,
                (SELECT count(*) FROM industrial.assets) AS assets,
                (SELECT count(*) FROM industrial.sensors) AS sensors,
                (SELECT count(*) FROM industrial.sensor_readings) AS readings,
                (SELECT count(*) FROM industrial.assets WHERE status = 'healthy') AS healthy,
                (SELECT count(*) FROM industrial.assets WHERE status = 'warning') AS warning,
                (SELECT count(*) FROM industrial.assets WHERE status = 'critical') AS critical,
                (SELECT count(*) FROM industrial.assets WHERE status = 'unknown') AS unknown,
                (SELECT count(*) FROM industrial.sensor_readings WHERE quality_code = 'good') AS good,
                (SELECT count(*) FROM industrial.sensor_readings WHERE quality_code = 'bad') AS bad,
                (SELECT count(*) FROM industrial.sensor_readings WHERE quality_code = 'uncertain') AS uncertain,
                (SELECT min(ts) FROM industrial.sensor_readings) AS first_reading_at,
                (SELECT max(ts) FROM industrial.sensor_readings) AS last_reading_at
            """);

        DataTotalsDto totals;
        AssetHealthDto health;
        DataQualityDto quality;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            totals = new DataTotalsDto(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
            health = new AssetHealthDto(reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7));
            quality = new DataQualityDto(
                reader.GetInt64(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
                reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12));
        }

        var usersByRole = new Dictionary<string, long>();
        await using (var roles = dataSource.CreateCommand("""
            SELECT r.name, count(u.id)
            FROM auth.roles r
            LEFT JOIN auth.users u ON u.is_active AND auth.primary_role(u.id) = r.name
            GROUP BY r.name, r.priority
            ORDER BY r.priority
            """))
        await using (var reader = await roles.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                usersByRole[reader.GetString(0)] = reader.GetInt64(1);
            }
        }

        return Results.Ok(new AdminSummaryDto(
            totals.Readings > 0,
            totals,
            health,
            quality,
            usersByRole,
            await imports.GetLastCompletedJobAsync(cancellationToken),
            await imports.ListJobsAsync(10, null, cancellationToken)));
    }

    private static async Task<IResult> GetOpsSummaryAsync(
        ClaimsPrincipal user,
        IAssetRepository assets,
        IAlertRepository alerts,
        IMessageRepository messages,
        CancellationToken cancellationToken)
    {
        var userId = user.GetUserId();
        var visibleAssets = await assets.ListAsync(userId, null, cancellationToken);
        var openAlarms = await alerts.ListAsync(userId, openOnly: true, null, null, 500, cancellationToken);
        var recent = await alerts.ListAsync(userId, openOnly: false, null, null, 10, cancellationToken);

        long CountStatus(string status) => visibleAssets.LongCount(a => a.Status == status);
        long CountSeverity(string severity) => openAlarms.LongCount(a => a.Severity == severity);

        return Results.Ok(new OpsSummaryDto(
            visibleAssets.Any(a => a.LastReadingAt is not null),
            new AssetHealthDto(CountStatus("healthy"), CountStatus("warning"), CountStatus("critical"), CountStatus("unknown")),
            new OpenAlarmCountsDto(CountSeverity("critical"), CountSeverity("warning"), CountSeverity("info")),
            await messages.CountUnreadAsync(userId, cancellationToken),
            visibleAssets,
            recent));
    }
}
