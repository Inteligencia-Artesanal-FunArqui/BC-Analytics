namespace OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;

/// <summary>Identity extracted from a validated JWT.</summary>
public sealed record TokenPrincipal(int UserId, string Role);

/// <summary>Known role names carried in the JWT role claim.</summary>
public static class Roles
{
    public const string Owner = "owner";
    public const string Provider = "provider";
    public const string Technician = "technician";
    public const string Admin = "admin";

    /// <summary>Internal service-to-service calls.</summary>
    public const string Service = "service";
}
