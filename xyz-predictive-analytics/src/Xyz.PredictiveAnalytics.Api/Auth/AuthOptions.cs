namespace Xyz.PredictiveAnalytics.Api.Auth;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Issuer { get; set; } = "xyz-predictive-analytics";

    public string Audience { get; set; } = "xyz-clients";

    /// <summary>HMAC-SHA256 key, at least 32 bytes. Supply through user secrets or the Auth__SigningKey environment variable.</summary>
    public string SigningKey { get; set; } = "";

    public int AccessTokenMinutes { get; set; } = 120;

    public int RefreshTokenDays { get; set; } = 14;

    public string RefreshCookieName { get; set; } = "xyz_refresh";
}
