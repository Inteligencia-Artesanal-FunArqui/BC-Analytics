namespace OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;

/// <summary>
/// Token service interface for JWT validation
/// </summary>
public interface ITokenService
{
    /// <summary>Validate a JWT and return the user id, or null if invalid.</summary>
    Task<int?> ValidateToken(string token);

    /// <summary>Validate a JWT and return user id + role, or null if invalid.</summary>
    Task<TokenPrincipal?> ValidateTokenPrincipal(string token);
}
