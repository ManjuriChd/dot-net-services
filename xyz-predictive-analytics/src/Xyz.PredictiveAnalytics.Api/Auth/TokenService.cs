using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Xyz.PredictiveAnalytics.Api.Auth;

public sealed record AuthenticatedUser(Guid Id, string Email, string FullName, string Role);

public sealed record IssuedAccessToken(string Token, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, string TokenId);

public sealed class TokenService(IOptions<AuthOptions> options, TimeProvider timeProvider)
{
    private readonly JsonWebTokenHandler _handler = new();

    public IssuedAccessToken CreateAccessToken(AuthenticatedUser user, Guid sessionId)
    {
        var settings = options.Value;
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.AddMinutes(settings.AccessTokenMinutes);
        var tokenId = Guid.NewGuid().ToString("N");

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = settings.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [XyzClaims.Subject] = user.Id.ToString(),
                [XyzClaims.Email] = user.Email,
                [XyzClaims.Name] = user.FullName,
                [XyzClaims.Role] = user.Role,
                [XyzClaims.Session] = sessionId.ToString(),
                [XyzClaims.TokenId] = tokenId
            },
            SigningCredentials = new SigningCredentials(CreateSigningKey(settings.SigningKey), SecurityAlgorithms.HmacSha256)
        };

        return new IssuedAccessToken(_handler.CreateToken(descriptor), now, expiresAt, tokenId);
    }

    public DateTimeOffset NextRefreshTokenExpiry() =>
        timeProvider.GetUtcNow().AddDays(options.Value.RefreshTokenDays);

    public static SymmetricSecurityKey CreateSigningKey(string key) => new(Encoding.UTF8.GetBytes(key));

    public static string NewRefreshToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(64));

    public static byte[] HashRefreshToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
