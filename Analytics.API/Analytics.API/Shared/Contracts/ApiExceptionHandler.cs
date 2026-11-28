using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace OsitoPolar.Analytics.Service.Shared.Contracts;

/// <summary>Maps exceptions to ProblemDetails; 500s and framework parsing errors never leak the exception message.</summary>
public class ApiExceptionHandler : IExceptionHandler
{
    private readonly ILogger<ApiExceptionHandler> _logger;

    public ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) => _logger = logger;

    public static (int Status, string Title) Map(Exception ex) => ex switch
    {
        KeyNotFoundException => (404, "Not found"),
        UnauthorizedAccessException => (403, "Forbidden"),
        Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException => (409, "Conflict"),
        ArgumentException or FormatException or BadHttpRequestException or JsonException => (400, "Validation failed"),
        InvalidOperationException => (409, "Conflict"),
        _ => (500, "Internal server error")
    };

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var (status, title) = Map(exception);
        if (status == 500) _logger.LogError(exception, "Unhandled exception");
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = status == 500 ? "An unexpected error occurred."
                : exception is JsonException or BadHttpRequestException or FormatException or Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException
                    ? "The request could not be processed."
                    : exception.Message
        };
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(problem, (JsonSerializerOptions?)null, "application/problem+json", ct);
        return true;
    }
}

public static class ApiContractExtensions
{
    public static IServiceCollection AddApiContract(this IServiceCollection services)
    {
        services.AddProblemDetails();
        services.AddExceptionHandler<ApiExceptionHandler>();
        return services;
    }

    public static IApplicationBuilder UseApiExceptionHandler(this IApplicationBuilder app) => app.UseExceptionHandler();
}
