using Npgsql;
using NpgsqlTypes;

namespace Xyz.PredictiveAnalytics.Api.Auth;

public sealed record ClientInfo(string? UserAgent, string? IpAddress);

public sealed record RotatedSession(AuthenticatedUser User, Guid SessionId);

public sealed record EndedSession(Guid UserId, Guid SessionId);

public interface IAuthRepository
{
    Task<AuthenticatedUser?> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken);

    Task<AuthenticatedUser?> GetUserAsync(Guid userId, CancellationToken cancellationToken);

    Task StartSessionAsync(
        Guid userId,
        Guid sessionId,
        byte[] refreshTokenHash,
        DateTimeOffset expiresAt,
        ClientInfo client,
        CancellationToken cancellationToken);

    /// <summary>Swaps a live refresh token for a new one in the same session. Returns null when the token is unknown, revoked or expired.</summary>
    Task<RotatedSession?> RotateRefreshTokenAsync(
        byte[] presentedHash,
        byte[] newHash,
        DateTimeOffset newExpiresAt,
        ClientInfo client,
        CancellationToken cancellationToken);

    /// <summary>Revokes every token in the session the refresh token belongs to. Returns the session's user, if any token was live.</summary>
    Task<EndedSession?> EndSessionByRefreshTokenAsync(byte[] presentedHash, CancellationToken cancellationToken);

    Task<Guid?> EndSessionAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<bool> IsSessionActiveAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> EndUserSessionsAsync(Guid userId, CancellationToken cancellationToken);
}

public sealed class AuthRepository(NpgsqlDataSource dataSource) : IAuthRepository
{
    public async Task<AuthenticatedUser?> VerifyCredentialsAsync(
        string email,
        string password,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT user_id, email, full_name, role FROM auth.verify_credentials(@email, @password)");
        command.Parameters.AddWithValue("email", email);
        command.Parameters.AddWithValue("password", password);

        var user = await ReadUserAsync(command, cancellationToken);
        if (user is not null)
        {
            await using var touch = dataSource.CreateCommand("UPDATE auth.users SET last_login_at = now() WHERE id = @id");
            touch.Parameters.AddWithValue("id", user.Id);
            await touch.ExecuteNonQueryAsync(cancellationToken);
        }

        return user;
    }

    public async Task<AuthenticatedUser?> GetUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT u.id, u.email, u.full_name, auth.primary_role(u.id)
            FROM auth.users u
            WHERE u.id = @id AND u.is_active AND auth.primary_role(u.id) IS NOT NULL
            """);
        command.Parameters.AddWithValue("id", userId);
        return await ReadUserAsync(command, cancellationToken);
    }

    public async Task StartSessionAsync(
        Guid userId,
        Guid sessionId,
        byte[] refreshTokenHash,
        DateTimeOffset expiresAt,
        ClientInfo client,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO auth.refresh_tokens (user_id, session_id, token_hash, expires_at, user_agent, ip)
            VALUES (@userId, @sessionId, @hash, @expiresAt, @userAgent, @ip)
            """);
        AddTokenParameters(command, userId, sessionId, refreshTokenHash, expiresAt, client);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<RotatedSession?> RotateRefreshTokenAsync(
        byte[] presentedHash,
        byte[] newHash,
        DateTimeOffset newExpiresAt,
        ClientInfo client,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Guid oldTokenId;
        Guid sessionId;
        AuthenticatedUser user;
        await using (var find = new NpgsqlCommand("""
            SELECT t.id, t.session_id, u.id AS user_id, u.email, u.full_name, auth.primary_role(u.id) AS role
            FROM auth.refresh_tokens t
            JOIN auth.users u ON u.id = t.user_id
            WHERE t.token_hash = @hash
              AND t.revoked_at IS NULL
              AND t.expires_at > now()
              AND u.is_active
            FOR UPDATE OF t
            """, connection, transaction))
        {
            find.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = presentedHash });
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(5))
            {
                return null;
            }

            oldTokenId = reader.GetGuid(0);
            sessionId = reader.GetGuid(1);
            user = new AuthenticatedUser(
                reader.GetGuid(2), reader.GetString(3), reader.GetString(4), Roles.Canonical(reader.GetString(5)));
        }

        Guid newTokenId;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO auth.refresh_tokens (user_id, session_id, token_hash, expires_at, user_agent, ip)
            VALUES (@userId, @sessionId, @hash, @expiresAt, @userAgent, @ip)
            RETURNING id
            """, connection, transaction))
        {
            AddTokenParameters(insert, user.Id, sessionId, newHash, newExpiresAt, client);
            newTokenId = (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        await using (var revoke = new NpgsqlCommand(
            "UPDATE auth.refresh_tokens SET revoked_at = now(), replaced_by = @newId WHERE id = @oldId",
            connection,
            transaction))
        {
            revoke.Parameters.AddWithValue("newId", newTokenId);
            revoke.Parameters.AddWithValue("oldId", oldTokenId);
            await revoke.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new RotatedSession(user, sessionId);
    }

    public async Task<EndedSession?> EndSessionByRefreshTokenAsync(byte[] presentedHash, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE auth.refresh_tokens
            SET revoked_at = now()
            WHERE session_id = (SELECT session_id FROM auth.refresh_tokens WHERE token_hash = @hash)
              AND revoked_at IS NULL
            RETURNING user_id, session_id
            """);
        command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = presentedHash });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new EndedSession(reader.GetGuid(0), reader.GetGuid(1))
            : null;
    }

    public async Task<Guid?> EndSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE auth.refresh_tokens
            SET revoked_at = now()
            WHERE session_id = @sessionId AND revoked_at IS NULL
            RETURNING user_id
            """);
        command.Parameters.AddWithValue("sessionId", sessionId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public async Task<IReadOnlyList<Guid>> EndUserSessionsAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE auth.refresh_tokens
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

        return ids.Distinct().ToList();
    }

    public async Task<bool> IsSessionActiveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT EXISTS (
                SELECT 1 FROM auth.refresh_tokens
                WHERE session_id = @sessionId AND revoked_at IS NULL AND expires_at > now())
            """);
        command.Parameters.AddWithValue("sessionId", sessionId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static void AddTokenParameters(
        NpgsqlCommand command,
        Guid userId,
        Guid sessionId,
        byte[] hash,
        DateTimeOffset expiresAt,
        ClientInfo client)
    {
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("sessionId", sessionId);
        command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = hash });
        command.Parameters.AddWithValue("expiresAt", expiresAt);
        command.Parameters.Add(new NpgsqlParameter("userAgent", NpgsqlDbType.Text) { Value = (object?)Truncate(client.UserAgent, 512) ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("ip", NpgsqlDbType.Text) { Value = (object?)client.IpAddress ?? DBNull.Value });
    }

    private static string? Truncate(string? value, int length) =>
        value is null || value.Length <= length ? value : value[..length];

    private static async Task<AuthenticatedUser?> ReadUserAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AuthenticatedUser(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), Roles.Canonical(reader.GetString(3)));
    }
}
