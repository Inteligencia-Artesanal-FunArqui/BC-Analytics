using System.Text.Json;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;

namespace OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware.Components;

/// <summary>
/// Validates the bearer token and sets HttpContext.Items["User"].
/// Endpoints are protected by default: missing/invalid token gives 401
/// unless the endpoint is marked [AllowAnonymous].
/// </summary>
public class RequestAuthorizationMiddleware
{
    private readonly RequestDelegate _next;

    public RequestAuthorizationMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, ITokenService tokenService)
    {
        var path = context.Request.Path.Value?.ToLowerInvariant() ?? "";
        if (path.Contains("/swagger") || path == "/health" || path == "/healthz")
        {
            await _next(context);
            return;
        }

        var principal = await TryReadPrincipal(context, tokenService);
        if (principal != null)
            context.Items["User"] = new User(principal.UserId, "", "") { Role = principal.Role };

        if (principal == null && !IsAnonymousAllowed(context))
        {
            await WriteUnauthorized(context);
            return;
        }

        await _next(context);
    }

    private static async Task<TokenPrincipal?> TryReadPrincipal(HttpContext context, ITokenService tokenService)
    {
        var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;

        var token = authHeader.Substring("Bearer ".Length).Trim();
        return await tokenService.ValidateTokenPrincipal(token);
    }

    // The most specific attribute wins: a method-level [Authorize] beats a class-level [AllowAnonymous].
    private static bool IsAnonymousAllowed(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint == null)
            return true; // no endpoint (404 / preflight): nothing to protect

        var decision = false;
        foreach (var meta in endpoint.Metadata)
        {
            var name = meta.GetType().Name;
            if (name == "AllowAnonymousAttribute" || meta is Microsoft.AspNetCore.Authorization.IAllowAnonymous)
                decision = true;
            else if (name == "AuthorizeAttribute" || meta is Microsoft.AspNetCore.Authorization.IAuthorizeData)
                decision = false;
        }
        return decision;
    }

    private static async Task WriteUnauthorized(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/problem+json";
        context.Response.Headers["WWW-Authenticate"] = "Bearer";
        var problem = new
        {
            type = "https://tools.ietf.org/html/rfc9110#section-15.5.2",
            title = "Unauthorized",
            status = 401,
            detail = "A valid bearer token is required."
        };
        await context.Response.WriteAsync(JsonSerializer.Serialize(problem));
    }
}
