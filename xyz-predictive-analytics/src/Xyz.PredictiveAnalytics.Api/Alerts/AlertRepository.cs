using Npgsql;
using Xyz.PredictiveAnalytics.Api.Infrastructure;

namespace Xyz.PredictiveAnalytics.Api.Alerts;

public sealed record AlertDto(
    Guid Id,
    Guid AssetId,
    string AssetCode,
    string AssetName,
    string PlantCode,
    Guid? SensorId,
    string? SensorTag,
    string Severity,
    string Status,
    string Source,
    string Title,
    string Detail,
    double? ObservedValue,
    double? ExpectedLow,
    double? ExpectedHigh,
    DateTimeOffset? ObservedAt,
    DateTimeOffset CreatedAt,
    string? AcknowledgedBy,
    DateTimeOffset? AcknowledgedAt,
    DateTimeOffset? ResolvedAt);

public static class AlertStatuses
{
    public const string Acknowledged = "acknowledged";
    public const string Investigating = "investigating";
    public const string Resolved = "resolved";
    public const string Closed = "closed";

    public static readonly string[] Open = ["generated", "notified", Acknowledged, Investigating];

    /// <summary>Lifecycle order; an alert can only move forward.</summary>
    public static readonly string[] Order = ["generated", "notified", Acknowledged, Investigating, Resolved, Closed];
}

public enum AlertUpdateOutcome
{
    Updated,
    NotFound,
    InvalidTransition
}

public interface IAlertRepository
{
    Task<IReadOnlyList<AlertDto>> ListAsync(
        Guid userId,
        bool openOnly,
        string? severity,
        Guid? assetId,
        int limit,
        CancellationToken cancellationToken);

    Task<(AlertUpdateOutcome Outcome, AlertDto? Alert)> UpdateStatusAsync(
        Guid userId,
        Guid alertId,
        string status,
        CancellationToken cancellationToken);

    Task<WorkOrderDto?> CreateWorkOrderAsync(
        Guid userId, Guid alertId, string action, DateOnly? dueDate, CancellationToken cancellationToken);

    Task<(AlertUpdateOutcome Outcome, AlertDto? Alert)> MarkFalsePositiveAsync(
        Guid userId, Guid alertId, CancellationToken cancellationToken);
}

public sealed record WorkOrderDto(Guid Id, Guid AssetId, Guid AlertId, string Action, DateOnly? DueDate, string Status);

public sealed class AlertRepository(NpgsqlDataSource dataSource) : IAlertRepository
{
    private const string SelectAlert = """
        SELECT al.id, al.asset_id, a.code AS asset_code, a.name AS asset_name, p.code AS plant_code,
               al.sensor_id, s.tag AS sensor_tag, al.severity, al.status, al.source, al.title, al.detail,
               al.observed_value, al.expected_low, al.expected_high, al.observed_at, al.created_at,
               u.email AS acknowledged_by, al.acknowledged_at, al.resolved_at
        FROM industrial.alerts al
        JOIN industrial.assets a ON a.id = al.asset_id
        JOIN industrial.plants p ON p.id = a.plant_id
        LEFT JOIN industrial.sensors s ON s.id = al.sensor_id
        LEFT JOIN auth.users u ON u.id = al.acknowledged_by
        WHERE a.plant_id IN (SELECT auth.visible_plants(@userId))
        """;

    public async Task<IReadOnlyList<AlertDto>> ListAsync(
        Guid userId,
        bool openOnly,
        string? severity,
        Guid? assetId,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            {SelectAlert}
              AND (NOT @openOnly OR al.status = ANY(@openStatuses))
              AND (@severity::text IS NULL OR al.severity = @severity)
              AND (@assetId::uuid IS NULL OR al.asset_id = @assetId)
            ORDER BY al.created_at DESC
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("openOnly", openOnly);
        command.Parameters.AddWithValue("openStatuses", AlertStatuses.Open);
        command.Parameters.AddWithValue("severity", (object?)severity ?? DBNull.Value);
        command.Parameters.AddWithValue("assetId", (object?)assetId ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadAsync(command, cancellationToken);
    }

    public async Task<(AlertUpdateOutcome Outcome, AlertDto? Alert)> UpdateStatusAsync(
        Guid userId,
        Guid alertId,
        string status,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        string? current;
        await using (var find = new NpgsqlCommand($"{SelectAlert} AND al.id = @id FOR UPDATE OF al", connection, transaction))
        {
            find.Parameters.AddWithValue("userId", userId);
            find.Parameters.AddWithValue("id", alertId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            current = await reader.ReadAsync(cancellationToken) ? reader.Get<string>("status") : null;
        }

        if (current is null)
        {
            return (AlertUpdateOutcome.NotFound, null);
        }

        var from = Array.IndexOf(AlertStatuses.Order, current);
        var to = Array.IndexOf(AlertStatuses.Order, status);
        if (to <= from)
        {
            return (AlertUpdateOutcome.InvalidTransition, null);
        }

        await using (var update = new NpgsqlCommand("""
            UPDATE industrial.alerts
            SET status = @status,
                acknowledged_by = COALESCE(acknowledged_by, @userId),
                acknowledged_at = COALESCE(acknowledged_at, now()),
                resolved_at = CASE WHEN @status IN ('resolved', 'closed') THEN COALESCE(resolved_at, now()) END
            WHERE id = @id
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddWithValue("userId", userId);
            update.Parameters.AddWithValue("id", alertId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var refresh = new NpgsqlCommand("SELECT industrial.refresh_asset_status()", connection, transaction))
        {
            await refresh.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        await using var reload = dataSource.CreateCommand($"{SelectAlert} AND al.id = @id");
        reload.Parameters.AddWithValue("userId", userId);
        reload.Parameters.AddWithValue("id", alertId);
        return (AlertUpdateOutcome.Updated, (await ReadAsync(reload, cancellationToken)).Single());
    }

    public async Task<WorkOrderDto?> CreateWorkOrderAsync(
        Guid userId, Guid alertId, string action, DateOnly? dueDate, CancellationToken cancellationToken)
    {
        await using var find = dataSource.CreateCommand($"{SelectAlert} AND al.id = @id");
        find.Parameters.AddWithValue("userId", userId);
        find.Parameters.AddWithValue("id", alertId);
        var alert = (await ReadAsync(find, cancellationToken)).SingleOrDefault();
        if (alert is null)
        {
            return null;
        }

        await using var insert = dataSource.CreateCommand("""
            INSERT INTO industrial.maintenance_actions (asset_id, action, due_date, completion_status)
            VALUES (@assetId, @action, @dueDate, 'planned')
            RETURNING id
            """);
        insert.Parameters.AddWithValue("assetId", alert.AssetId);
        insert.Parameters.AddWithValue("action", action);
        insert.Parameters.Add(new NpgsqlParameter("dueDate", NpgsqlTypes.NpgsqlDbType.Date)
        {
            Value = dueDate is { } date ? date : DBNull.Value
        });
        var id = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;

        if (alert.Status is "generated" or "notified")
        {
            await UpdateStatusAsync(userId, alertId, AlertStatuses.Acknowledged, cancellationToken);
        }

        return new WorkOrderDto(id, alert.AssetId, alertId, action, dueDate, "planned");
    }

    public async Task<(AlertUpdateOutcome Outcome, AlertDto? Alert)> MarkFalsePositiveAsync(
        Guid userId, Guid alertId, CancellationToken cancellationToken)
    {
        await using var find = dataSource.CreateCommand($"{SelectAlert} AND al.id = @id");
        find.Parameters.AddWithValue("userId", userId);
        find.Parameters.AddWithValue("id", alertId);
        var alert = (await ReadAsync(find, cancellationToken)).SingleOrDefault();
        if (alert is null)
        {
            return (AlertUpdateOutcome.NotFound, null);
        }

        if (alert.Status is "resolved" or "closed")
        {
            return (AlertUpdateOutcome.InvalidTransition, alert);
        }

        await using var update = dataSource.CreateCommand("""
            UPDATE industrial.alerts
            SET status = 'closed',
                resolved_at = coalesce(resolved_at, now()),
                detail = detail || ' Marked as a false positive.'
            WHERE id = @id
            """);
        update.Parameters.AddWithValue("id", alertId);
        await update.ExecuteNonQueryAsync(cancellationToken);

        await using var reload = dataSource.CreateCommand($"{SelectAlert} AND al.id = @id");
        reload.Parameters.AddWithValue("userId", userId);
        reload.Parameters.AddWithValue("id", alertId);
        return (AlertUpdateOutcome.Updated, (await ReadAsync(reload, cancellationToken)).Single());
    }

    private static async Task<IReadOnlyList<AlertDto>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var alerts = new List<AlertDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            alerts.Add(new AlertDto(
                reader.Get<Guid>("id"),
                reader.Get<Guid>("asset_id"),
                reader.Get<string>("asset_code"),
                reader.Get<string>("asset_name"),
                reader.Get<string>("plant_code"),
                reader.GetNullable<Guid>("sensor_id"),
                reader.GetNullableString("sensor_tag"),
                reader.Get<string>("severity"),
                reader.Get<string>("status"),
                reader.Get<string>("source"),
                reader.Get<string>("title"),
                reader.Get<string>("detail"),
                reader.GetNullable<double>("observed_value"),
                reader.GetNullable<double>("expected_low"),
                reader.GetNullable<double>("expected_high"),
                reader.GetNullable<DateTimeOffset>("observed_at"),
                reader.Get<DateTimeOffset>("created_at"),
                reader.GetNullableString("acknowledged_by"),
                reader.GetNullable<DateTimeOffset>("acknowledged_at"),
                reader.GetNullable<DateTimeOffset>("resolved_at")));
        }

        return alerts;
    }
}
