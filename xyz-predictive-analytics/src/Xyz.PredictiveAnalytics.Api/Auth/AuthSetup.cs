using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Xyz.PredictiveAnalytics.Api.Auth;

public static class AuthSetup
{
    public static IServiceCollection AddXyzAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthOptions>()
            .Bind(configuration.GetSection(AuthOptions.SectionName))
            .Validate(o => Encoding.UTF8.GetByteCount(o.SigningKey) >= 32,
                "Auth:SigningKey must be at least 32 bytes. Set it with user secrets or the Auth__SigningKey environment variable.")
            .Validate(o => o.AccessTokenMinutes > 0 && o.RefreshTokenDays > 0,
                "Auth:AccessTokenMinutes and Auth:RefreshTokenDays must be positive.")
            .ValidateOnStart();

        services.AddSingleton<TokenService>();
        services.AddSingleton<IAuthRepository, AuthRepository>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthOptions>>((jwt, authOptions) =>
            {
                var auth = authOptions.Value;
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = auth.Issuer,
                    ValidAudience = auth.Audience,
                    IssuerSigningKey = TokenService.CreateSigningKey(auth.SigningKey),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ValidateIssuerSigningKey = true,
                    ClockSkew = TimeSpan.Zero,
                    NameClaimType = XyzClaims.Email,
                    RoleClaimType = XyzClaims.Role
                };
                jwt.Events = new JwtBearerEvents
                {
                    // Browsers cannot set headers on WebSocket requests, so SignalR sends the token in the query string.
                    OnMessageReceived = context =>
                    {
                        var token = context.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(token) && context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                        {
                            context.Token = token;
                        }

                        return Task.CompletedTask;
                    },
                    // A JWT stays cryptographically valid until it expires; checking its session makes logout immediate.
                    OnTokenValidated = async context =>
                    {
                        var sessionId = context.Principal?.GetSessionId();
                        var sessions = context.HttpContext.RequestServices.GetRequiredService<IAuthRepository>();
                        if (sessionId is null
                            || !await sessions.IsSessionActiveAsync(sessionId.Value, context.HttpContext.RequestAborted))
                        {
                            context.Fail("The session has ended. Sign in again.");
                        }
                    }
                };
            });

        services.AddMemoryCache();
        services.AddScoped<IPermissionStore, PermissionStore>();
        services.AddScoped<IAuthorizationHandler, SessionPermissionHandler>();

        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.AdminOnly, policy => policy.RequireRole(Roles.Admin, "admin"))
            .AddPolicy(Policies.ManagerOrAdmin, policy => policy.RequireRole(Roles.Admin, Roles.Manager, "admin", "manager"))
            .AddPolicy(Policies.AssetsWrite, policy =>
                policy.AddRequirements(new TablePermissionRequirement("core.assets", "write")))
            .AddPolicy(Policies.ImportsRead, policy =>
                policy.AddRequirements(new TablePermissionRequirement("ops.import_jobs", "read")))
            .AddPolicy(Policies.RequireAnyUser, policy =>
                policy.RequireRole(Roles.User, Roles.Manager, Roles.Admin, "user", "manager", "admin"));

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RateLimitPolicies.Login, http =>
                RateLimitPartition.GetFixedWindowLimiter(
                    http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
        });

        return services;
    }
}
