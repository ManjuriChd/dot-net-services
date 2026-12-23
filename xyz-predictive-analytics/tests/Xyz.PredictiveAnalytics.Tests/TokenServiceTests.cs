using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Tests;

public class TokenServiceTests
{
    private static readonly AuthenticatedUser Admin = new(Guid.NewGuid(), "admin@xyz.local", "XYZ Admin", Roles.Admin);

    private static TokenService CreateService() => new(
        Options.Create(new AuthOptions
        {
            Issuer = "xyz-tests",
            Audience = "xyz-tests",
            SigningKey = ApiFactory.SigningKey,
            AccessTokenMinutes = 30,
            RefreshTokenDays = 14
        }),
        TimeProvider.System);

    [Fact]
    public void Access_token_lasts_exactly_thirty_minutes()
    {
        var token = CreateService().CreateAccessToken(Admin, Guid.NewGuid());

        Assert.Equal(TimeSpan.FromMinutes(30), token.ExpiresAt - token.IssuedAt);
        var jwt = new JsonWebToken(token.Token);
        Assert.Equal(1800, (jwt.ValidTo - jwt.IssuedAt).TotalSeconds);
    }

    [Fact]
    public void Access_token_carries_role_session_and_unique_id()
    {
        var service = CreateService();
        var sessionId = Guid.NewGuid();
        var first = service.CreateAccessToken(Admin, sessionId);
        var second = service.CreateAccessToken(Admin, sessionId);

        var jwt = new JsonWebToken(first.Token);
        Assert.Equal(Roles.Admin, jwt.GetClaim(XyzClaims.Role).Value);
        Assert.Equal(Admin.Id.ToString(), jwt.Subject);
        Assert.Equal(sessionId.ToString(), jwt.GetClaim(XyzClaims.Session).Value);
        Assert.NotEqual(first.TokenId, second.TokenId);
    }

    [Fact]
    public void Refresh_tokens_are_random_and_hashed()
    {
        var a = TokenService.NewRefreshToken();
        var b = TokenService.NewRefreshToken();

        Assert.NotEqual(a, b);
        Assert.Equal(32, TokenService.HashRefreshToken(a).Length);
        Assert.Equal(TokenService.HashRefreshToken(a), TokenService.HashRefreshToken(a));
    }
}
