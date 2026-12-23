using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace Xyz.PredictiveAnalytics.Api.Auth;

public sealed record TablePermission(bool CanRead, bool CanWrite, int Version = 1);

public sealed record PermissionRow(
    Guid Id,
    string Role,
    string TableName,
    bool CanRead,
    bool CanWrite,
    int Version,
    DateTimeOffset UpdatedAt);

public sealed record UpdatePermissionRequest(bool CanRead, bool CanWrite, int ExpectedVersion);

public sealed class TablePermissionRequirement(string tableName, string action) : IAuthorizationRequirement
{
    public string TableName { get; } = tableName;
    public string Action { get; } = action;
}

public static class PermissionCache
{
    public static string Key(Guid sessionId) => $"perm_snapshot:{sessionId}";
}

public interface IPermissionStore
{
    Task<IReadOnlyDictionary<string, TablePermission>> CreateSnapshotAsync(
        Guid userId, Guid sessionId, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, TablePermission>?> GetSnapshotAsync(
        Guid sessionId, CancellationToken cancellationToken);

    Task RevokeSnapshotAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> RevokeUserSnapshotsAsync(Guid userId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PermissionRow>> ListAsync(CancellationToken cancellationToken);

    Task<int?> UpdateAsync(
        Guid id, bool canRead, bool canWrite, int expectedVersion, Guid adminId, CancellationToken cancellationToken);
}

public sealed class PermissionStore(NpgsqlDataSource dataSource) : IPermissionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<IReadOnlyDictionary<string, TablePermission>> CreateSnapshotAsync(
        Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO auth.session_snapshots (session_id, user_id, permissions_json)
            VALUES (@sessionId, @userId, auth.permission_snapshot(@userId))
            RETURNING permissions_json::text
            """);
        command.Parameters.AddWithValue("sessionId", sessionId);
        command.Parameters.AddWithValue("userId", userId);
        var json = (string?)await command.ExecuteScalarAsync(cancellationToken);
        return Parse(json);
    }

    public async Task<IReadOnlyDictionary<string, TablePermission>?> GetSnapshotAsync(
        Guid sessionId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT permissions_json::text
            FROM auth.session_snapshots
            WHERE session_id = @sessionId AND revoked_at IS NULL
            """);
        command.Parameters.AddWithValue("sessionId", sessionId);
        var json = await command.ExecuteScalarAsync(cancellationToken) as string;
        return json is null ? null : Parse(json);
    }

    public async Task RevokeSnapshotAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE auth.session_snapshots
            SET revoked_at = now()
            WHERE session_id = @sessionId AND revoked_at IS NULL
            """);
        command.Parameters.AddWithValue("sessionId", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> RevokeUserSnapshotsAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE auth.session_snapshots
            SET revoked_at = now()
            WHERE user_id = @userId AND revoked_at IS NULL
            RETURNING session_id
            """);
        command.Parameters.AddWithValue("userId", userId);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    public async Task<IReadOnlyList<PermissionRow>> ListAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT p.id, r.name, p.table_name, p.can_read, p.can_write, p.version, p.updated_at
            FROM auth.role_table_permissions p
            JOIN auth.roles r ON r.id = p.role_id
            ORDER BY r.priority, p.table_name
            """);
        var rows = new List<PermissionRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new PermissionRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.GetBoolean(4),
                reader.GetInt32(5),
                reader.GetFieldValue<DateTimeOffset>(6)));
        }

        return rows;
    }

    public async Task<int?> UpdateAsync(
        Guid id, bool canRead, bool canWrite, int expectedVersion, Guid adminId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT auth.update_table_permission(@id, @canRead, @canWrite, @expectedVersion, @adminId)
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("canRead", canRead);
        command.Parameters.AddWithValue("canWrite", canWrite);
        command.Parameters.AddWithValue("expectedVersion", expectedVersion);
        command.Parameters.AddWithValue("adminId", adminId);
        var version = await command.ExecuteScalarAsync(cancellationToken);
        return version is int value ? value : null;
    }

    private static Dictionary<string, TablePermission> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, TablePermission>(StringComparer.OrdinalIgnoreCase);
        }

        var parsed = JsonSerializer.Deserialize<Dictionary<string, TablePermission>>(json, JsonOptions);
        return parsed is null
            ? new Dictionary<string, TablePermission>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, TablePermission>(parsed, StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class SessionPermissionHandler(IMemoryCache cache, IPermissionStore store)
    : AuthorizationHandler<TablePermissionRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        TablePermissionRequirement requirement)
    {
        if (!Guid.TryParse(context.User.FindFirst(XyzClaims.Session)?.Value, out var sessionId))
        {
            return;
        }

        var snapshot = await cache.GetOrCreateAsync(PermissionCache.Key(sessionId), async entry =>
        {
            entry.SlidingExpiration = TimeSpan.FromMinutes(30);
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(8);
            var loaded = await store.GetSnapshotAsync(sessionId, CancellationToken.None);
            if (loaded is null)
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15);
                return new Dictionary<string, TablePermission>(StringComparer.OrdinalIgnoreCase);
            }

            return loaded;
        });

        if (snapshot is not null
            && snapshot.TryGetValue(requirement.TableName, out var permission)
            && (requirement.Action == "write" ? permission.CanWrite : permission.CanRead))
        {
            context.Succeed(requirement);
        }
    }
}
