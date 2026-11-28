using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware.Components;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Configuration;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using Xunit;

namespace Analytics.Tests;

public class AuthTests
{
    private const string Secret = "unit-test-secret-unit-test-secret-1234";

    private static TokenSettings Settings(bool requireIssuer = false) =>
        new() { Secret = Secret, RequireIssuer = requireIssuer };

    private static string Mint(int userId, string? role, string? issuer = null, string? audience = null,
        string? secret = null, DateTime? expires = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Sid, userId.ToString()), new(ClaimTypes.Name, "u") };
        if (role != null) claims.Add(new Claim(ClaimTypes.Role, role));
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = issuer,
            Audience = audience,
            Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(secret ?? Secret)),
                SecurityAlgorithms.HmacSha256Signature)
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private static TokenService Tokens(bool requireIssuer = false) =>
        new(Options.Create(Settings(requireIssuer)));

    private static (RequestAuthorizationMiddleware mw, Func<bool> nextCalled) Build()
    {
        var called = false;
        var mw = new RequestAuthorizationMiddleware(_ => { called = true; return Task.CompletedTask; });
        return (mw, () => called);
    }

    private static DefaultHttpContext Ctx(string? bearer, params object[] metadata)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/api/v1/things";
        ctx.Response.Body = new MemoryStream();
        if (bearer != null) ctx.Request.Headers["Authorization"] = "Bearer " + bearer;
        ctx.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), "test"));
        return ctx;
    }

    // ---- middleware ----

    [Fact]
    public async Task NoToken_ProtectedEndpoint_Returns401ProblemJson()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(null);

        await mw.InvokeAsync(ctx, Tokens());

        Assert.Equal(401, ctx.Response.StatusCode);
        Assert.Equal("application/problem+json", ctx.Response.ContentType);
        Assert.False(nextCalled());
        ctx.Response.Body.Position = 0;
        var body = JsonDocument.Parse(await new StreamReader(ctx.Response.Body).ReadToEndAsync());
        Assert.Equal(401, body.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task InvalidToken_ProtectedEndpoint_Returns401()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx("not-a-jwt");

        await mw.InvokeAsync(ctx, Tokens());

        Assert.Equal(401, ctx.Response.StatusCode);
        Assert.False(nextCalled());
    }

    [Fact]
    public async Task WrongSignature_Returns401()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(Mint(5, "owner", secret: "another-secret-another-secret-123456"));

        await mw.InvokeAsync(ctx, Tokens());

        Assert.Equal(401, ctx.Response.StatusCode);
        Assert.False(nextCalled());
    }

    [Fact]
    public async Task ExpiredToken_Returns401()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(Mint(5, "owner", expires: DateTime.UtcNow.AddMinutes(-1)));

        await mw.InvokeAsync(ctx, Tokens());

        Assert.Equal(401, ctx.Response.StatusCode);
        Assert.False(nextCalled());
    }

    [Fact]
    public async Task ValidToken_PassesAndSetsUserWithRole()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(Mint(42, "Owner"));

        await mw.InvokeAsync(ctx, Tokens());

        Assert.True(nextCalled());
        var user = Assert.IsType<User>(ctx.Items["User"]);
        Assert.Equal(42, user.Id);
        Assert.Equal("owner", user.Role);
    }

    [Fact]
    public async Task AllowAnonymousEndpoint_NoToken_Passes()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(null, new AllowAnonymousAttribute());

        await mw.InvokeAsync(ctx, Tokens());

        Assert.True(nextCalled());
        Assert.False(ctx.Items.ContainsKey("User"));
    }

    [Fact]
    public async Task AllowAnonymousEndpoint_WithValidToken_StillSetsUser()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(Mint(7, "provider"), new AllowAnonymousAttribute());

        await mw.InvokeAsync(ctx, Tokens());

        Assert.True(nextCalled());
        Assert.Equal(7, Assert.IsType<User>(ctx.Items["User"]).Id);
    }

    [Fact]
    public async Task MethodLevelAuthorize_BeatsClassLevelAllowAnonymous()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(null, new AllowAnonymousAttribute(), new AuthorizeAttribute());

        await mw.InvokeAsync(ctx, Tokens());

        Assert.Equal(401, ctx.Response.StatusCode);
        Assert.False(nextCalled());
    }

    [Fact]
    public async Task SwaggerPath_IsSkipped()
    {
        var (mw, nextCalled) = Build();
        var ctx = Ctx(null);
        ctx.Request.Path = "/swagger/index.html";

        await mw.InvokeAsync(ctx, Tokens());

        Assert.True(nextCalled());
    }

    // ---- token service ----

    [Fact]
    public async Task Token_WithoutIssuerOrAudience_AcceptedWhenNotRequired()
    {
        var principal = await Tokens().ValidateTokenPrincipal(Mint(1, "owner"));
        Assert.NotNull(principal);
    }

    [Fact]
    public async Task Token_WithoutIssuerOrAudience_RejectedWhenRequired()
    {
        var principal = await Tokens(requireIssuer: true).ValidateTokenPrincipal(Mint(1, "owner"));
        Assert.Null(principal);
    }

    [Fact]
    public async Task Token_WithMatchingIssuerAndAudience_AcceptedWhenRequired()
    {
        var principal = await Tokens(requireIssuer: true)
            .ValidateTokenPrincipal(Mint(1, "owner", "ositopolar", "ositopolar"));
        Assert.NotNull(principal);
    }

    [Fact]
    public async Task Token_WithWrongIssuer_Rejected()
    {
        var principal = await Tokens().ValidateTokenPrincipal(Mint(1, "owner", "evil", "ositopolar"));
        Assert.Null(principal);
    }

    [Fact]
    public async Task Token_WithWrongAudience_Rejected()
    {
        var principal = await Tokens().ValidateTokenPrincipal(Mint(1, "owner", "ositopolar", "other"));
        Assert.Null(principal);
    }

    [Fact]
    public async Task ServiceTokenHandler_AddsBearerAcceptedAsServiceRole()
    {
        string? sent = null;
        var inner = new CaptureHandler(r => sent = r.Headers.Authorization?.Parameter);
        var handler = new ServiceTokenHandler(Options.Create(Settings(requireIssuer: true))) { InnerHandler = inner };
        using var client = new HttpClient(handler);

        await client.GetAsync("http://internal/api/v1/ping");

        Assert.NotNull(sent);
        var principal = await Tokens(requireIssuer: true).ValidateTokenPrincipal(sent!);
        Assert.NotNull(principal);
        Assert.Equal(Roles.Service, principal!.Role);
    }

    private sealed class CaptureHandler(Action<HttpRequestMessage> capture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            capture(request);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    // ---- caller identity helpers ----

    private static HttpContext WithCaller(int id, string role)
    {
        var ctx = new DefaultHttpContext();
        ctx.Items["User"] = new User(id, "", "") { Role = role };
        return ctx;
    }

    [Fact]
    public void Self_IsAllowed() =>
        Assert.Null(WithCaller(5, "owner").EnsureSelfOrPrivileged(5));

    [Fact]
    public void MissingClaimedId_MeansCaller_IsAllowed() =>
        Assert.Null(WithCaller(5, "owner").EnsureSelfOrPrivileged(null));

    [Fact]
    public void OtherUser_Returns403()
    {
        var result = Assert.IsType<ObjectResult>(WithCaller(5, "owner").EnsureSelfOrPrivileged(6));
        Assert.Equal(403, result.StatusCode);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("service")]
    public void PrivilegedRoles_MayActForOthers(string role) =>
        Assert.Null(WithCaller(1, role).EnsureSelfOrPrivileged(99));

    [Fact]
    public void NoCaller_Returns401()
    {
        var result = Assert.IsType<ObjectResult>(new DefaultHttpContext().EnsureSelfOrPrivileged(5));
        Assert.Equal(401, result.StatusCode);
    }

    [Fact]
    public void RequireRoles_RejectsOtherRoles_AllowsListed()
    {
        var attr = new RequireRolesAttribute(Roles.Admin, Roles.Service);

        var denied = FilterCtx(WithCaller(1, "owner"));
        attr.OnAuthorization(denied);
        Assert.Equal(403, Assert.IsType<ObjectResult>(denied.Result).StatusCode);

        var allowed = FilterCtx(WithCaller(1, "service"));
        attr.OnAuthorization(allowed);
        Assert.Null(allowed.Result);
    }

    private static Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext FilterCtx(HttpContext http) =>
        new(new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()),
            new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>());
}
