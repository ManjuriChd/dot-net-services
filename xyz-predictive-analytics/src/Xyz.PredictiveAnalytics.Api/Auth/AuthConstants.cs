namespace Xyz.PredictiveAnalytics.Api.Auth;

public static class Roles
{
    public const string Admin = "Admin";
    public const string Manager = "Manager";
    public const string User = "User";

    /// <summary>The database stores lowercase names. Tokens and policies use the blueprint names.</summary>
    public static string Canonical(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "admin" => Admin,
        "manager" => Manager,
        "user" => User,
        _ => role ?? User
    };
}

public static class Policies
{
    public const string AdminOnly = "AdminOnly";
    public const string ManagerOrAdmin = "ManagerOrAdmin";
    public const string AssetsWrite = "AssetsWrite";
    public const string ImportsRead = "ImportsRead";
    public const string RequireAnyUser = "RequireAnyUser";
}

public static class ImportKinds
{
    public const string Assets = "assets";
    public const string Sensors = "sensors";
    public const string Telemetry = "telemetry";
    public const string Combined = "combined";

    public static readonly string[] Blueprint = [Assets, Sensors, Telemetry];
}

public static class XyzClaims
{
    public const string Subject = "sub";
    public const string Email = "email";
    public const string Name = "name";
    public const string Role = "role";
    public const string Session = "sid";
    public const string TokenId = "jti";
}

public static class RateLimitPolicies
{
    public const string Login = "login";
}
