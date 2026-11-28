using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OsitoPolar.Analytics.Service.Shared.Contracts;
using Xunit;

namespace Analytics.Tests;

public class ApiExceptionHandlerTests
{
    [Theory]
    [InlineData(typeof(KeyNotFoundException), 404)]
    [InlineData(typeof(UnauthorizedAccessException), 403)]
    [InlineData(typeof(ArgumentException), 400)]
    [InlineData(typeof(InvalidOperationException), 409)]
    [InlineData(typeof(NotSupportedException), 500)]
    public void Maps_status(Type type, int status) =>
        Assert.Equal(status, ApiExceptionHandler.Map((Exception)Activator.CreateInstance(type)!).Status);

    [Fact]
    public async Task Unhandled_exception_is_problem_json_without_message()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        var handler = new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance);
        Assert.True(await handler.TryHandleAsync(ctx, new NotSupportedException("db password=abc"), default));
        ctx.Response.Body.Position = 0;
        var body = new StreamReader(ctx.Response.Body).ReadToEnd();
        Assert.Equal(500, ctx.Response.StatusCode);
        Assert.StartsWith("application/problem+json", ctx.Response.ContentType);
        Assert.DoesNotContain("password", body);
    }

    [Fact]
    public async Task Framework_parsing_errors_do_not_echo_internals()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        var handler = new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance);
        await handler.TryHandleAsync(ctx, new System.Text.Json.JsonException("$.secretField at line 3"), default);
        ctx.Response.Body.Position = 0;
        Assert.DoesNotContain("secretField", new StreamReader(ctx.Response.Body).ReadToEnd());
        Assert.Equal(400, ctx.Response.StatusCode);
    }
}
