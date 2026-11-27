using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Configuration;

namespace OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;

/// <summary>
/// Validates HS256 JWTs signed by the IAM service (shared secret).
/// </summary>
public class TokenService : ITokenService
{
    private readonly TokenSettings _tokenSettings;

    public TokenService(IOptions<TokenSettings> tokenSettings)
    {
        _tokenSettings = tokenSettings.Value;
    }

    public async Task<int?> ValidateToken(string token)
    {
        return (await ValidateTokenPrincipal(token))?.UserId;
    }

    public async Task<TokenPrincipal?> ValidateTokenPrincipal(string token)
    {
        if (string.IsNullOrEmpty(token))
            return null;

        var tokenHandler = new JsonWebTokenHandler();
        var key = Encoding.ASCII.GetBytes(_tokenSettings.Secret);

        try
        {
            var result = await tokenHandler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(key),
                ValidateIssuer = false,
                ValidateAudience = false,
                ClockSkew = TimeSpan.Zero
            });

            if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt)
                return null;

            if (!IssuerAndAudienceAccepted(jwt))
                return null;

            var sid = jwt.Claims.FirstOrDefault(c => c.Type == ClaimTypes.Sid)?.Value;
            if (!int.TryParse(sid, out var userId))
                return null;

            var role = jwt.Claims.FirstOrDefault(c => c.Type == ClaimTypes.Role)?.Value ?? string.Empty;
            return new TokenPrincipal(userId, role.ToLowerInvariant());
        }
        catch (Exception e)
        {
            Console.WriteLine($"[TokenService] Token validation failed: {e.GetType().Name}");
            return null;
        }
    }

    private bool IssuerAndAudienceAccepted(JsonWebToken jwt)
    {
        var hasIssuer = !string.IsNullOrEmpty(jwt.Issuer);
        var audiences = jwt.Audiences.ToList();
        var hasAudience = audiences.Count > 0;

        if (_tokenSettings.RequireIssuer && (!hasIssuer || !hasAudience))
            return false;
        if (hasIssuer && jwt.Issuer != _tokenSettings.Issuer)
            return false;
        if (hasAudience && !audiences.Contains(_tokenSettings.Audience))
            return false;
        return true;
    }
}
