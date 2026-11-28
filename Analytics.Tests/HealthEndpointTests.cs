using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OsitoPolar.Shared.Health;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware.Components;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Configuration;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using Xunit;

namespace Analytics.Tests;

public class HealthEndpointTests
{
    private static List<RouteEndpoint> HealthEndpoints()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOsitoHealth();
        var app = builder.Build();
        app.MapOsitoHealth();
        return ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
    }

    [Fact]
    public void Live_and_ready_are_mapped_and_anonymous()
    {
        var eps = HealthEndpoints();
        Assert.Contains(eps, e => e.RoutePattern.RawText == "/health/live");
        Assert.Contains(eps, e => e.RoutePattern.RawText == "/health/ready");
        Assert.All(eps, e => Assert.NotNull(e.Metadata.GetMetadata<IAllowAnonymous>()));
    }

    [Fact]
    public async Task Auth_middleware_lets_health_probes_through_without_a_token()
    {
        foreach (var ep in HealthEndpoints())
        {
            var called = false;
            var mw = new RequestAuthorizationMiddleware(_ => { called = true; return Task.CompletedTask; });
            var ctx = new DefaultHttpContext();
            ctx.Response.Body = new MemoryStream();
            ctx.SetEndpoint(ep);
            await mw.InvokeAsync(ctx, new TokenService(Options.Create(new TokenSettings { Secret = "unit-test-secret-unit-test-secret-1234" })));
            Assert.True(called, ep.RoutePattern.RawText);
        }
    }
}
