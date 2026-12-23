namespace Xyz.PredictiveAnalytics.Api.Auth;

public static class Roles
{
    public const string Admin = "admin";
    public const string Manager = "manager";
    public const string User = "user";
}

public static class Policies
{
    public const string AdminOnly = "AdminOnly";
    public const string ManagerOrAdmin = "ManagerOrAdmin";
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
