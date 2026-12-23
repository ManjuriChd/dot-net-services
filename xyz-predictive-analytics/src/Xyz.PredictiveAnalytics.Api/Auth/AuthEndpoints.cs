using System.Security.Claims;
using Microsoft.Extensions.Options;
using Xyz.PredictiveAnalytics.Api.Audit;

namespace Xyz.PredictiveAnalytics.Api.Auth;

public sealed record LoginRequest(string? Email, string? Password);

public sealed record UserDto(Guid Id, string Email, string FullName, string Role);

public sealed record SessionResponse(string AccessToken, DateTimeOffset ExpiresAt, int ExpiresInSeconds, UserDto User);

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth");

        group.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Login)
            .WithSummary("Sign in. Returns a 2-hour access token and sets the refresh token as an HttpOnly cookie.");

        group.MapPost("/refresh", RefreshAsync)
            .AllowAnonymous()
            .WithSummary("Exchange the refresh cookie for a new 2-hour access token. Rotates the refresh token.");

        group.MapPost("/logout", LogoutAsync)
            .AllowAnonymous()
            .WithSummary("Revoke the session. Its refresh token and every access token issued for it stop working.");

        group.MapGet("/me", MeAsync)
            .RequireAuthorization()
            .WithSummary("The signed-in user and role.");

        return app;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext http,
        IAuthRepository repository,
        TokenService tokens,
        IOptions<AuthOptions> options,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["credentials"] = ["Email and password are required."]
            });
        }

        var user = await repository.VerifyCredentialsAsync(request.Email, request.Password, cancellationToken);
        if (user is null)
        {
            await audit.WriteAsync(null, "login_failed", "user", null, new { email = request.Email.Trim() }, cancellationToken);
            return Results.Problem(
                title: "Sign-in failed",
                detail: "Invalid email or password.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var sessionId = Guid.NewGuid();
        var refreshToken = TokenService.NewRefreshToken();
        var refreshExpiresAt = tokens.NextRefreshTokenExpiry();
        await repository.StartSessionAsync(
            user.Id, sessionId, TokenService.HashRefreshToken(refreshToken), refreshExpiresAt, ClientOf(http), cancellationToken);

        var access = tokens.CreateAccessToken(user, sessionId);
        SetRefreshCookie(http, options.Value, refreshToken, refreshExpiresAt);
        await audit.WriteAsync(user.Id, "login", "session", sessionId.ToString(), null, cancellationToken);

        return Results.Ok(ToResponse(access, user));
    }

    private static async Task<IResult> RefreshAsync(
        HttpContext http,
        IAuthRepository repository,
        TokenService tokens,
        IOptions<AuthOptions> options,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!http.Request.Cookies.TryGetValue(settings.RefreshCookieName, out var presented) || string.IsNullOrEmpty(presented))
        {
            return SessionEnded();
        }

        var nextToken = TokenService.NewRefreshToken();
        var nextExpiresAt = tokens.NextRefreshTokenExpiry();
        var rotated = await repository.RotateRefreshTokenAsync(
            TokenService.HashRefreshToken(presented),
            TokenService.HashRefreshToken(nextToken),
            nextExpiresAt,
            ClientOf(http),
            cancellationToken);

        if (rotated is null)
        {
            ClearRefreshCookie(http, settings);
            return SessionEnded();
        }

        var access = tokens.CreateAccessToken(rotated.User, rotated.SessionId);
        SetRefreshCookie(http, settings, nextToken, nextExpiresAt);
        await audit.WriteAsync(rotated.User.Id, "token_refresh", "session", rotated.SessionId.ToString(), null, cancellationToken);

        return Results.Ok(ToResponse(access, rotated.User));
    }

    private static async Task<IResult> LogoutAsync(
        HttpContext http,
        IAuthRepository repository,
        IOptions<AuthOptions> options,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        Guid? userId = null;

        if (http.Request.Cookies.TryGetValue(settings.RefreshCookieName, out var presented) && !string.IsNullOrEmpty(presented))
        {
            userId = await repository.EndSessionByRefreshTokenAsync(TokenService.HashRefreshToken(presented), cancellationToken);
        }
        else if (http.User.GetSessionId() is { } sessionId)
        {
            userId = await repository.EndSessionAsync(sessionId, cancellationToken);
        }

        ClearRefreshCookie(http, settings);
        if (userId is not null)
        {
            await audit.WriteAsync(userId, "logout", "session", null, null, cancellationToken);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(
        ClaimsPrincipal principal,
        IAuthRepository repository,
        CancellationToken cancellationToken)
    {
        var user = await repository.GetUserAsync(principal.GetUserId(), cancellationToken);
        return user is null ? SessionEnded() : Results.Ok(ToDto(user));
    }

    private static SessionResponse ToResponse(IssuedAccessToken access, AuthenticatedUser user) =>
        new(access.Token,
            access.ExpiresAt,
            (int)(access.ExpiresAt - access.IssuedAt).TotalSeconds,
            ToDto(user));

    private static UserDto ToDto(AuthenticatedUser user) => new(user.Id, user.Email, user.FullName, user.Role);

    private static IResult SessionEnded() =>
        Results.Problem(
            title: "Session ended",
            detail: "Sign in again.",
            statusCode: StatusCodes.Status401Unauthorized);

    private static ClientInfo ClientOf(HttpContext http) =>
        new(http.Request.Headers.UserAgent.ToString(), http.Connection.RemoteIpAddress?.ToString());

    private static void SetRefreshCookie(HttpContext http, AuthOptions settings, string token, DateTimeOffset expiresAt) =>
        http.Response.Cookies.Append(settings.RefreshCookieName, token, CookieOptionsFor(http, expiresAt));

    private static void ClearRefreshCookie(HttpContext http, AuthOptions settings) =>
        http.Response.Cookies.Delete(settings.RefreshCookieName, CookieOptionsFor(http, null));

    private static CookieOptions CookieOptionsFor(HttpContext http, DateTimeOffset? expiresAt) => new()
    {
        HttpOnly = true,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Strict,
        Path = "/api/auth",
        Expires = expiresAt,
        IsEssential = true
    };
}
