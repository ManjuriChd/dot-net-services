using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xyz.PredictiveAnalytics.Api.Audit;
using Xyz.PredictiveAnalytics.Api.Auth;
using Xyz.PredictiveAnalytics.Api.DataImport;
using Xyz.PredictiveAnalytics.Api.Simulation;

namespace Xyz.PredictiveAnalytics.Tests;

/// <summary>Runs the real pipeline (JWT, policies, cookies, rate limits) with in-memory fakes instead of PostgreSQL.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string SigningKey = "test-signing-key-that-is-at-least-32-bytes-long";

    public FakeAuthRepository Auth { get; } = new();

    public FakeImportRepository Imports { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Xyz", "Host=localhost;Database=unused;Username=unused;Password=unused");
        builder.UseSetting("Auth:SigningKey", SigningKey);
        builder.UseSetting("Import:StoragePath", Path.Combine(Path.GetTempPath(), "xyz-import-tests"));

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IAuthRepository>(Auth);
            services.AddSingleton<IImportRepository>(Imports);
            services.AddSingleton<IAuditLog, NullAuditLog>();

            var backgroundServices = services
                .Where(d => d.ServiceType == typeof(IHostedService)
                            && (d.ImplementationType == typeof(ImportWorker) || d.ImplementationType == typeof(SensorSimulator)))
                .ToList();
            foreach (var descriptor in backgroundServices)
            {
                services.Remove(descriptor);
            }
        });
    }

    public HttpClient CreateApiClient() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
}

public sealed class NullAuditLog : IAuditLog
{
    public Task WriteAsync(Guid? userId, string action, string? entity, string? entityId, object? details, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

public sealed class FakeAuthRepository : IAuthRepository
{
    public static readonly AuthenticatedUser Admin = new(Guid.NewGuid(), "admin@xyz.local", "XYZ Admin", Roles.Admin);
    public static readonly AuthenticatedUser Manager = new(Guid.NewGuid(), "manager@xyz.local", "XYZ Manager", Roles.Manager);
    public static readonly AuthenticatedUser User = new(Guid.NewGuid(), "user@xyz.local", "XYZ User", Roles.User);

    private static readonly Dictionary<string, (AuthenticatedUser User, string Password)> Accounts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [Admin.Email] = (Admin, "Admin@123"),
            [Manager.Email] = (Manager, "Manager@123"),
            [User.Email] = (User, "User@123")
        };

    private sealed record Token(Guid UserId, Guid SessionId, DateTimeOffset ExpiresAt)
    {
        public bool Revoked { get; set; }
    }

    private readonly ConcurrentDictionary<string, Token> _tokens = new();
    private readonly object _gate = new();

    public Task<AuthenticatedUser?> VerifyCredentialsAsync(string email, string password, CancellationToken cancellationToken) =>
        Task.FromResult(Accounts.TryGetValue(email.Trim(), out var account) && account.Password == password ? account.User : null);

    public Task<AuthenticatedUser?> GetUserAsync(Guid userId, CancellationToken cancellationToken) =>
        Task.FromResult(Accounts.Values.Select(a => a.User).FirstOrDefault(u => u.Id == userId));

    public Task StartSessionAsync(Guid userId, Guid sessionId, byte[] refreshTokenHash, DateTimeOffset expiresAt,
        ClientInfo client, CancellationToken cancellationToken)
    {
        _tokens[Convert.ToHexString(refreshTokenHash)] = new Token(userId, sessionId, expiresAt);
        return Task.CompletedTask;
    }

    public async Task<RotatedSession?> RotateRefreshTokenAsync(byte[] presentedHash, byte[] newHash, DateTimeOffset newExpiresAt,
        ClientInfo client, CancellationToken cancellationToken)
    {
        Token? current;
        lock (_gate)
        {
            if (!_tokens.TryGetValue(Convert.ToHexString(presentedHash), out current)
                || current.Revoked
                || current.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                return null;
            }

            current.Revoked = true;
            _tokens[Convert.ToHexString(newHash)] = new Token(current.UserId, current.SessionId, newExpiresAt);
        }

        var user = await GetUserAsync(current.UserId, cancellationToken);
        return new RotatedSession(user!, current.SessionId);
    }

    public Task<Guid?> EndSessionByRefreshTokenAsync(byte[] presentedHash, CancellationToken cancellationToken) =>
        _tokens.TryGetValue(Convert.ToHexString(presentedHash), out var token)
            ? EndSessionAsync(token.SessionId, cancellationToken)
            : Task.FromResult<Guid?>(null);

    public Task<Guid?> EndSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        Guid? userId = null;
        lock (_gate)
        {
            foreach (var token in _tokens.Values.Where(t => t.SessionId == sessionId && !t.Revoked))
            {
                token.Revoked = true;
                userId = token.UserId;
            }
        }

        return Task.FromResult(userId);
    }

    public Task<bool> IsSessionActiveAsync(Guid sessionId, CancellationToken cancellationToken) =>
        Task.FromResult(_tokens.Values.Any(t => t.SessionId == sessionId && !t.Revoked && t.ExpiresAt > DateTimeOffset.UtcNow));
}

public sealed class FakeImportRepository : IImportRepository
{
    private readonly ConcurrentDictionary<Guid, ImportJob> _jobs = new();

    public IReadOnlyCollection<ImportJob> Jobs => _jobs.Values.ToList();

    public Task<ImportJob> CreateJobAsync(Guid userId, string fileName, string fileType, long fileSizeBytes,
        CancellationToken cancellationToken)
    {
        var job = new ImportJob(Guid.NewGuid(), userId, "admin@xyz.local", fileName, fileType, fileSizeBytes, "queued",
            0, 0, null, JsonDocument.Parse("[]").RootElement.Clone(), DateTimeOffset.UtcNow, null, null);
        _jobs[job.Id] = job;
        return Task.FromResult(job);
    }

    public Task<IReadOnlyList<ImportJob>> ListJobsAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ImportJob>>(_jobs.Values.OrderByDescending(j => j.CreatedAt).Take(limit).ToList());

    public Task<ImportJob?> GetJobAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(_jobs.GetValueOrDefault(id));

    public Task<ImportJob?> GetLastCompletedJobAsync(CancellationToken cancellationToken) =>
        Task.FromResult<ImportJob?>(null);

    public Task<IReadOnlyList<Guid>> GetPendingJobIdsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public Task<ImportJob?> StartJobAsync(Guid id, CancellationToken cancellationToken) => GetJobAsync(id, cancellationToken);

    public Task<ImportJob> CompleteJobAsync(Guid id, string organizationCode, ParseResult parsed, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<ImportJob> FailJobAsync(Guid id, string reason, ParseResult? parsed, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
