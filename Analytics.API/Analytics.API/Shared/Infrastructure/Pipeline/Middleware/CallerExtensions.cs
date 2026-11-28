using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;

namespace OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware;

/// <summary>Helpers to read the authenticated caller and enforce identity rules.</summary>
public static class CallerExtensions
{
    public static User? GetCaller(this HttpContext context) => context.Items["User"] as User;

    public static bool IsPrivileged(this User caller) =>
        caller.Role == Roles.Admin || caller.Role == Roles.Service;

    /// <summary>
    /// Returns null when the caller may act for <paramref name="claimedUserId"/>
    /// (same user, admin or internal service). 401 without caller, 403 on mismatch.
    /// A null claimed id means "the caller" and is always allowed.
    /// </summary>
    public static IActionResult? EnsureSelfOrPrivileged(this HttpContext context, int? claimedUserId)
    {
        var caller = context.GetCaller();
        if (caller == null)
            return new ObjectResult(new ProblemDetails { Status = 401, Title = "Unauthorized" }) { StatusCode = 401 };
        if (claimedUserId is null || claimedUserId == 0 || caller.IsPrivileged() || claimedUserId == caller.Id)
            return null;
        return new ObjectResult(new ProblemDetails
        {
            Status = 403,
            Title = "Forbidden",
            Detail = "The supplied user id does not match the authenticated user."
        }) { StatusCode = 403 };
    }
}

/// <summary>Restricts an action or controller to the listed roles (case-insensitive).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class RequireRolesAttribute : Attribute, IAuthorizationFilter
{
    private readonly string[] _roles;

    public RequireRolesAttribute(params string[] roles)
    {
        _roles = roles;
    }

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var caller = context.HttpContext.GetCaller();
        if (caller == null)
        {
            context.Result = new ObjectResult(new ProblemDetails { Status = 401, Title = "Unauthorized" }) { StatusCode = 401 };
            return;
        }
        if (!_roles.Contains(caller.Role, StringComparer.OrdinalIgnoreCase))
            context.Result = new ObjectResult(new ProblemDetails { Status = 403, Title = "Forbidden" }) { StatusCode = 403 };
    }
}
