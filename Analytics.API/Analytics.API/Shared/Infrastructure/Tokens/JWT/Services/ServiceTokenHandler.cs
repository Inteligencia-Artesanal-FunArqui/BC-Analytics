using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Configuration;

namespace OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;

/// <summary>
/// Adds a short-lived service token to outgoing internal calls so protected
/// endpoints of sibling services accept them (role "service").
/// </summary>
public class ServiceTokenHandler : DelegatingHandler
{
    private readonly TokenSettings _settings;

    public ServiceTokenHandler(IOptions<TokenSettings> settings)
    {
        _settings = settings.Value;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization is null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateServiceToken());
        return base.SendAsync(request, cancellationToken);
    }

    private string CreateServiceToken()
    {
        var key = Encoding.ASCII.GetBytes(_settings.Secret);
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Sid, "0"),
                new Claim(ClaimTypes.Name, "internal-service"),
                new Claim(ClaimTypes.Role, Roles.Service)
            }),
            Issuer = _settings.Issuer,
            Audience = _settings.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
