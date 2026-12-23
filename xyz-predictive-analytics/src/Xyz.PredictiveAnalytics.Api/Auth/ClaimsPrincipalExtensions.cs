using System.Security.Claims;

namespace Xyz.PredictiveAnalytics.Api.Auth;

public static class ClaimsPrincipalExtensions
{
    public static Guid GetUserId(this ClaimsPrincipal principal) =>
        Guid.Parse(principal.FindFirstValue(XyzClaims.Subject)
                   ?? throw new InvalidOperationException("The access token has no sub claim."));

    public static string GetRole(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(XyzClaims.Role) ?? Roles.User;

    public static Guid? GetSessionId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(XyzClaims.Session), out var sessionId) ? sessionId : null;
}
