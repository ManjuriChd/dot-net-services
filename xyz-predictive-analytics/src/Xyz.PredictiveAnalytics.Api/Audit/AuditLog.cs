using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Xyz.PredictiveAnalytics.Api.Audit;

public interface IAuditLog
{
    Task WriteAsync(
        Guid? userId,
        string action,
        string? entity,
        string? entityId,
        object? details,
        CancellationToken cancellationToken);
}

public sealed class AuditLog(NpgsqlDataSource dataSource, IHttpContextAccessor httpContextAccessor) : IAuditLog
{
    public async Task WriteAsync(
        Guid? userId,
        string action,
        string? entity,
        string? entityId,
        object? details,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO industrial.audit_logs (user_id, action, entity, entity_id, details, correlation_id)
            VALUES (@userId, @action, @entity, @entityId, @details, @correlationId)
            """);
        command.Parameters.Add(new NpgsqlParameter("userId", NpgsqlDbType.Uuid) { Value = (object?)userId ?? DBNull.Value });
        command.Parameters.AddWithValue("action", action);
        command.Parameters.Add(new NpgsqlParameter("entity", NpgsqlDbType.Text) { Value = (object?)entity ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("entityId", NpgsqlDbType.Text) { Value = (object?)entityId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("details", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(details ?? new { }) });
        command.Parameters.Add(new NpgsqlParameter("correlationId", NpgsqlDbType.Text)
        {
            Value = (object?)httpContextAccessor.HttpContext?.TraceIdentifier ?? DBNull.Value
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
