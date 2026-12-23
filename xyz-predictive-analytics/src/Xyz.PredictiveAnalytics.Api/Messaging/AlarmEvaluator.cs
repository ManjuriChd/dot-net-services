using Npgsql;
using NpgsqlTypes;
using Xyz.PredictiveAnalytics.Api.Infrastructure;

namespace Xyz.PredictiveAnalytics.Api.Messaging;

/// <summary>Runs industrial.evaluate_alarms and pushes each new alarm message to its recipient.</summary>
public sealed class AlarmEvaluator(NpgsqlDataSource dataSource, IAlarmNotifier notifier, ILogger<AlarmEvaluator> logger)
{
    /// <param name="sensorIds">Sensors to check; null checks every sensor.</param>
    /// <returns>The number of messages sent.</returns>
    public async Task<int> EvaluateAsync(IReadOnlyCollection<Guid>? sensorIds, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT message_id, user_id, alert_id, severity, title, body, asset_code, created_at
            FROM industrial.evaluate_alarms(@sensorIds)
            """);
        command.Parameters.Add(new NpgsqlParameter("sensorIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            Value = (object?)sensorIds?.ToArray() ?? DBNull.Value
        });

        var deliveries = new List<(Guid UserId, UserMessageDto Message)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                deliveries.Add((
                    reader.Get<Guid>("user_id"),
                    new UserMessageDto(
                        reader.Get<Guid>("message_id"),
                        "alarm",
                        reader.Get<string>("severity"),
                        reader.Get<string>("title"),
                        reader.Get<string>("body"),
                        reader.GetNullable<Guid>("alert_id"),
                        reader.GetNullableString("asset_code"),
                        false,
                        reader.Get<DateTimeOffset>("created_at"))));
            }
        }

        foreach (var (userId, message) in deliveries)
        {
            await notifier.SendToUserAsync(userId, message, cancellationToken);
        }

        if (deliveries.Count > 0)
        {
            logger.LogInformation(
                "Raised {AlarmCount} alarm(s); sent {MessageCount} message(s)",
                deliveries.Select(d => d.Message.AlarmId).Distinct().Count(),
                deliveries.Count);
        }

        return deliveries.Count;
    }
}
