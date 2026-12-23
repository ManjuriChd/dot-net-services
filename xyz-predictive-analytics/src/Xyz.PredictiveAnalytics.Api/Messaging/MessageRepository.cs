using Npgsql;
using NpgsqlTypes;
using Xyz.PredictiveAnalytics.Api.Infrastructure;

namespace Xyz.PredictiveAnalytics.Api.Messaging;

/// <summary>Matches the alarm payload in the architecture document; also used for import results.</summary>
public sealed record UserMessageDto(
    Guid Id,
    string Type,
    string Severity,
    string Title,
    string Body,
    Guid? AlarmId,
    string? AssetCode,
    bool IsRead,
    DateTimeOffset CreatedAt);

public sealed record Inbox(IReadOnlyList<UserMessageDto> Messages, long UnreadCount);

public interface IMessageRepository
{
    Task<UserMessageDto> CreateAsync(
        Guid userId,
        string type,
        string severity,
        string title,
        string body,
        CancellationToken cancellationToken);

    Task<Inbox> GetInboxAsync(Guid userId, bool unreadOnly, int limit, CancellationToken cancellationToken);

    Task<long> CountUnreadAsync(Guid userId, CancellationToken cancellationToken);

    Task<bool> MarkReadAsync(Guid userId, Guid messageId, CancellationToken cancellationToken);

    Task<int> MarkAllReadAsync(Guid userId, CancellationToken cancellationToken);
}

public sealed class MessageRepository(NpgsqlDataSource dataSource) : IMessageRepository
{
    private const string SelectColumns = """
        m.id, m.type, m.severity, m.title, m.body, m.alert_id, a.code AS asset_code, m.is_read, m.created_at
        """;

    public async Task<UserMessageDto> CreateAsync(
        Guid userId,
        string type,
        string severity,
        string title,
        string body,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            WITH m AS (
                INSERT INTO industrial.user_messages (user_id, type, severity, title, body)
                VALUES (@userId, @type, @severity, @title, @body)
                RETURNING *
            )
            SELECT {SelectColumns}
            FROM m
            LEFT JOIN industrial.alerts al ON al.id = m.alert_id
            LEFT JOIN industrial.assets a ON a.id = al.asset_id
            """);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("type", type);
        command.Parameters.AddWithValue("severity", severity);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("body", body);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Read(reader);
    }

    public async Task<Inbox> GetInboxAsync(Guid userId, bool unreadOnly, int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            SELECT {SelectColumns}
            FROM industrial.user_messages m
            LEFT JOIN industrial.alerts al ON al.id = m.alert_id
            LEFT JOIN industrial.assets a ON a.id = al.asset_id
            WHERE m.user_id = @userId AND (NOT @unreadOnly OR NOT m.is_read)
            ORDER BY m.created_at DESC
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("unreadOnly", unreadOnly);
        command.Parameters.AddWithValue("limit", limit);

        var messages = new List<UserMessageDto>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                messages.Add(Read(reader));
            }
        }

        return new Inbox(messages, await CountUnreadAsync(userId, cancellationToken));
    }

    public async Task<long> CountUnreadAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT count(*) FROM industrial.user_messages WHERE user_id = @userId AND NOT is_read");
        command.Parameters.AddWithValue("userId", userId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> MarkReadAsync(Guid userId, Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE industrial.user_messages SET is_read = true WHERE id = @id AND user_id = @userId");
        command.Parameters.AddWithValue("id", messageId);
        command.Parameters.AddWithValue("userId", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<int> MarkAllReadAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE industrial.user_messages SET is_read = true WHERE user_id = @userId AND NOT is_read");
        command.Parameters.AddWithValue("userId", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static UserMessageDto Read(NpgsqlDataReader reader) => new(
        reader.Get<Guid>("id"),
        reader.Get<string>("type"),
        reader.Get<string>("severity"),
        reader.Get<string>("title"),
        reader.Get<string>("body"),
        reader.GetNullable<Guid>("alert_id"),
        reader.GetNullableString("asset_code"),
        reader.Get<bool>("is_read"),
        reader.Get<DateTimeOffset>("created_at"));
}
