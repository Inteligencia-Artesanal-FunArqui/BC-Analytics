namespace OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Configuration;

/// <summary>
/// Token settings for JWT validation. Secret must match the IAM service.
/// </summary>
public class TokenSettings
{
    public string Secret { get; set; } = string.Empty;

    /// <summary>Expected token issuer.</summary>
    public string Issuer { get; set; } = "ositopolar";

    /// <summary>Expected token audience.</summary>
    public string Audience { get; set; } = "ositopolar";

    /// <summary>
    /// When false, tokens without iss/aud are still accepted (rollout tolerance).
    /// A token that carries a wrong iss/aud is always rejected.
    /// </summary>
    public bool RequireIssuer { get; set; } = false;
}
