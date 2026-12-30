using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Account;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;

/// <summary>
/// The request pipeline of Program around the Blazor hub: the Identity cookies, the security stamp validator and the real middlewares. A
/// stand-in endpoint takes the place of the hub and reports the request it received, so this covers what Fleeto refuses, not SignalR.
/// </summary>
public sealed class BlazorHubFixture : WebFixtureBase
{
    public const string AuthCookie = "__Host-fleeto-auth";

    /// <summary>The web address of the instance, as the fix would compare the Origin against (TestDatabase.Fqdn).</summary>
    public const string InstanceOrigin = "https://rmm.test.example";

    /// <summary>A sibling host under the same registrable domain (test.example): same-site, different origin.</summary>
    public const string SiblingOrigin = "https://status.test.example";

    private WebApplication? _app;

    public BlazorHubFixture() : base("web_blazor_hub")
    {
    }

    public HttpClient Client { get; private set; } = null!;

    protected override async Task<IServiceProvider> BuildServicesAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        AddServices(builder.Services);

        // As Program: AddIdentity = cookies + SignInManager + security stamp validator (AddServices added the core and stores).
        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = IdentityConstants.ApplicationScheme;
            options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
            options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
        }).AddIdentityCookies();
        new IdentityBuilder(typeof(ApplicationUser), typeof(ApplicationRole), builder.Services).AddSignInManager();
        builder.Services.Configure<SecurityStampValidatorOptions>(options =>
        {
            options.ValidationInterval = TimeSpan.FromMinutes(5);
            options.OnRefreshingPrincipal = context =>
            {
                TwoFactorGate.CarryOverSecondFactor(context.CurrentPrincipal, context.NewPrincipal);
                return Task.CompletedTask;
            };
        });
        builder.Services.ConfigureApplicationCookie(options =>
        {
            options.ExpireTimeSpan = TimeSpan.FromHours(12);
            options.SlidingExpiration = true;
            options.Cookie.Name = AuthCookie;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            // Exactly as Program: Lax, which does not withhold the cookie on a same-site, cross-origin request.
            options.Cookie.SameSite = SameSiteMode.Lax;
        });
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options =>
            options.AddPolicy(AccountEndpoints.AuthRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));

        _app = builder.Build();
        _app.UseRouting();
        _app.UseRateLimiter();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseMiddleware<BlazorHubOriginMiddleware>();
        _app.UseMiddleware<TwoFactorEnforcementMiddleware>();

        // Stand-in for the SignalR hub that AddInteractiveServerRenderMode maps at /_blazor. It reports what reached it,
        // so the test can see whether Fleeto's pipeline let a foreign-Origin handshake through to the hub.
        _app.MapGet("/_blazor", (HttpContext context) => Results.Ok(new HubReached(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier),
            context.Request.Headers.Origin.ToString()))).RequireAuthorization();

        // A page reads this before it opens its connection. The browser sends no Origin with a GET to the own address.
        _app.MapGet("/_blazor/initializers", () => Results.Ok(Array.Empty<string>())).RequireAuthorization();
        _app.MapPost("/_blazor/negotiate", () => Results.Ok()).RequireAuthorization();

        // Test only: the cookie a completed password + TOTP sign-in gets (amr=mfa), as AccountHostFixture does.
        _app.MapPost("/test/signin/{userId:guid}", async (Guid userId, SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users) =>
        {
            var user = await users.FindByIdAsync(userId.ToString());
            await signIn.SignInWithClaimsAsync(user!, isPersistent: false, [new Claim("amr", "mfa")]);
            return Results.Ok();
        }).AllowAnonymous();

        await _app.StartAsync();
        Client = _app.GetTestClient();
        Client.BaseAddress = new Uri(InstanceOrigin + "/");
        return _app.Services;
    }

    /// <summary>Signs a user in and returns the value of the issued <c>__Host-fleeto-auth</c> cookie.</summary>
    public async Task<string> SignInAsync(Guid userId)
    {
        var response = await Client.PostAsync($"/test/signin/{userId}", null);
        response.EnsureSuccessStatusCode();
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(v => v.StartsWith(AuthCookie + "=", StringComparison.Ordinal))
            : null;
        Assert.NotNull(cookie);
        return cookie!.Split(';', 2)[0]; // "__Host-fleeto-auth=<value>"
    }

    /// <summary>
    /// Sends a WebSocket handshake request to <c>/_blazor</c>, as a browser would: a GET with the upgrade headers and the
    /// given Origin, carrying the session cookie. (On a same-site cross-origin request the browser attaches the Lax cookie;
    /// the test attaches it to stand for that.) Returns the response and, when the hub was reached, what it saw.
    /// </summary>
    public async Task<(HttpStatusCode Status, HubReached? Hub)> HandshakeAsync(string cookie, string? origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/_blazor");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
        request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        request.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
        request.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        var response = await Client.SendAsync(request);
        HubReached? hub = null;
        if (response.StatusCode == HttpStatusCode.OK)
        {
            hub = JsonSerializer.Deserialize<HubReached>(await response.Content.ReadAsStringAsync(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

        return (response.StatusCode, hub);
    }

    /// <summary>A request that is no handshake, with only the headers given.</summary>
    public async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string cookie, string? origin = null, string? fetchSite = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (fetchSite is not null)
        {
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", fetchSite);
        }

        return (await Client.SendAsync(request)).StatusCode;
    }

    public override async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        await Database.DisposeAsync();
    }

    public sealed record HubReached(string? UserId, string Origin);
}

[CollectionDefinition(Name)]
public sealed class BlazorHubCollection : ICollectionFixture<BlazorHubFixture>
{
    public const string Name = "web-blazor-hub";
}

/// <summary>
/// A Blazor circuit opens only from the web address of the instance itself (<see cref="BlazorHubOriginMiddleware"/>).
/// </summary>
[Collection(BlazorHubCollection.Name)]
public sealed class BlazorHubOriginTests
{
    private readonly BlazorHubFixture _fixture;

    public BlazorHubOriginTests(BlazorHubFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task A_foreign_or_missing_origin_handshake_is_refused_before_the_hub()
    {
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        var cookie = await _fixture.SignInAsync(user.Id);

        // A page on a sibling host of the same registrable domain carries the Lax cookie but a foreign Origin: refused.
        var sibling = await _fixture.HandshakeAsync(cookie, BlazorHubFixture.SiblingOrigin);
        Assert.Equal(HttpStatusCode.Forbidden, sibling.Status);
        Assert.Null(sibling.Hub);

        // A handshake with no Origin at all is refused as well (a browser always sends one on a WebSocket handshake).
        var noOrigin = await _fixture.HandshakeAsync(cookie, origin: null);
        Assert.Equal(HttpStatusCode.Forbidden, noOrigin.Status);
        Assert.Null(noOrigin.Hub);
    }

    [Fact]
    public async Task A_page_reads_what_it_needs_before_it_opens_its_connection()
    {
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        var cookie = await _fixture.SignInAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, await _fixture.SendAsync(HttpMethod.Get, "/_blazor/initializers", cookie, fetchSite: "same-origin"));
        Assert.Equal(HttpStatusCode.OK, await _fixture.SendAsync(HttpMethod.Get, "/_blazor/initializers", cookie));
        Assert.Equal(HttpStatusCode.OK, await _fixture.SendAsync(HttpMethod.Post, "/_blazor/negotiate", cookie, BlazorHubFixture.InstanceOrigin));
    }

    [Fact]
    public async Task Another_address_and_a_post_without_an_origin_stay_refused()
    {
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        var cookie = await _fixture.SignInAsync(user.Id);

        Assert.Equal(HttpStatusCode.Forbidden, await _fixture.SendAsync(HttpMethod.Get, "/_blazor/initializers", cookie, fetchSite: "same-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await _fixture.SendAsync(HttpMethod.Get, "/_blazor/initializers", cookie, fetchSite: "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await _fixture.SendAsync(HttpMethod.Get, "/_blazor/initializers", cookie, BlazorHubFixture.SiblingOrigin));
        Assert.Equal(HttpStatusCode.Forbidden, await _fixture.SendAsync(HttpMethod.Post, "/_blazor/negotiate", cookie, BlazorHubFixture.SiblingOrigin));
        Assert.Equal(HttpStatusCode.Forbidden, await _fixture.SendAsync(HttpMethod.Post, "/_blazor/negotiate", cookie));
    }

    [Fact]
    public async Task The_instance_own_origin_handshake_reaches_the_hub()
    {
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        var cookie = await _fixture.SignInAsync(user.Id);

        var own = await _fixture.HandshakeAsync(cookie, BlazorHubFixture.InstanceOrigin);
        Assert.Equal(HttpStatusCode.OK, own.Status);
        Assert.Equal(user.Id.ToString(), own.Hub?.UserId);
    }
}
