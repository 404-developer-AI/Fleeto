using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Security;
using Fleeto.Web.Account;
using Fleeto.Web.Components.Pages;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;

/// <summary>The sign-in endpoints with the real limit per address, and the setup page, on an instance that has no admin yet.</summary>
public class CrossSiteSignInFixture : WebFixtureBase
{
    public const string AddressHeader = "X-Test-Address";
    private WebApplication? _app;

    public CrossSiteSignInFixture() : base("web_cross_site_sign_in")
    {
    }

    protected CrossSiteSignInFixture(string databaseName) : base(databaseName)
    {
    }

    /// <summary>What a test replaces of the services of web.</summary>
    protected virtual void Replace(IServiceCollection services)
    {
    }

    public HttpClient Client { get; private set; } = null!;

    protected override async Task<IServiceProvider> BuildServicesAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        AddServices(builder.Services);
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
        new IdentityBuilder(typeof(ApplicationUser), typeof(ApplicationRole), builder.Services).AddSignInManager();
        builder.Services.AddAuthorization();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddRazorComponents();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(AccountEndpoints.AuthRateLimitPolicy, AuthRateLimit.Partition);
        });
        Replace(builder.Services);

        _app = builder.Build();
        _app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[AddressHeader].ToString());
            return next(context);
        });
        _app.UseRouting();
        _app.UseMiddleware<CrossSiteSignInMiddleware>();
        _app.UseRateLimiter();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseAntiforgery();
        _app.MapAccountEndpoints();
        _app.MapEntraSignInEndpoints();
        _app.MapGet("/setup", () => new RazorComponentResult<Setup>());
        _app.MapGet("/test/antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!)).AllowAnonymous();
        await _app.StartAsync();
        Client = _app.GetTestClient();
        Client.BaseAddress = new Uri("https://localhost/");
        return _app.Services;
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
}

/// <summary>
/// What a page on another web site can make the browser of a visitor send to the sign-in endpoints and the setup page: it never uses
/// up the sign-in attempts of the visitor's address and never gets that address blocked. The limit itself stays.
/// </summary>
public sealed class CrossSiteSignInTests : IClassFixture<CrossSiteSignInFixture>
{
    private readonly CrossSiteSignInFixture _fixture;

    public CrossSiteSignInTests(CrossSiteSignInFixture fixture) => _fixture = fixture;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string address, string? site = null, string mode = "no-cors",
        string? origin = null, string? cookie = null, Dictionary<string, string>? form = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(CrossSiteSignInFixture.AddressHeader, address);
        if (site is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", site);
            request.Headers.Add("Sec-Fetch-Mode", mode);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }

        return await _fixture.Client.SendAsync(request);
    }

    /// <summary>A wrong password on the sign-in form, as the browser of the visitor posts it.</summary>
    private async Task<HttpResponseMessage> SignInAsync(string address, string origin = "https://localhost")
    {
        using var page = await SendAsync(HttpMethod.Get, "/test/antiforgery", address);
        return await SendAsync(HttpMethod.Post, "/api/account/login", address, "same-origin", "navigate", origin,
            page.Headers.GetValues("Set-Cookie").Single().Split(';')[0], new Dictionary<string, string>
            {
                ["Email"] = "nobody@example.com", ["Password"] = "wrong-password", ["__RequestVerificationToken"] = await page.Content.ReadAsStringAsync()
            });
    }

    [Fact]
    public async Task Images_of_another_page_on_the_entra_callback_leave_the_sign_in_attempts_alone()
    {
        const string visitor = "81.2.90.1";
        for (var i = 0; i < AuthRateLimit.Attempts * 2; i++)
        {
            using var image = await SendAsync(HttpMethod.Get, $"{EntraSignIn.CallbackPath}?i={i}", visitor, "cross-site");
        }

        using var signIn = await SignInAsync(visitor);
        Assert.Equal("/account/login?error=invalid", signIn.Headers.Location?.ToString());

        // Nor the attempts of somebody who comes back from Microsoft, whose browser holds the cookie of the sign-in it started.
        using var back = await SendAsync(HttpMethod.Get, EntraSignIn.CallbackPath, visitor, "cross-site", "navigate",
            cookie: EntraSignInEndpoints.CookieName + "=x");
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
    }

    [Theory]
    [InlineData("cross-site", "https://evil.example")]
    [InlineData("same-site", "https://other.localhost")]
    [InlineData(null, "https://evil.example")]
    public async Task Forms_another_page_posts_leave_the_sign_in_attempts_alone(string? site, string origin)
    {
        var visitor = $"81.2.91.{Math.Abs(HashCode.Combine(site, origin)) % 250 + 1}";
        foreach (var path in new[] { "/api/account/login", "/api/account/logout", "/api/account/entra/start", "/api/setup" })
        {
            for (var i = 0; i < AuthRateLimit.Attempts; i++)
            {
                using var post = await SendAsync(HttpMethod.Post, path, visitor, site, "navigate", origin, form: []);
                Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            }
        }

        using var signIn = await SignInAsync(visitor);
        Assert.Equal("/account/login?error=invalid", signIn.Headers.Location?.ToString());
    }

    [Fact]
    public async Task A_sign_in_works_behind_a_proxy_that_sends_another_host_name_on()
    {
        using var signIn = await SignInAsync("81.2.94.1", "https://rmm.example.com");
        Assert.Equal("/account/login?error=invalid", signIn.Headers.Location?.ToString());
    }

    [Fact]
    public async Task The_limit_still_stops_sign_ins_and_callbacks_that_go_on()
    {
        const string attacker = "81.2.92.1";
        for (var i = 0; i < AuthRateLimit.Attempts; i++)
        {
            using var attempt = await SignInAsync(attacker);
            Assert.Equal(HttpStatusCode.Redirect, attempt.StatusCode);
        }

        using var refused = await SignInAsync(attacker);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);

        foreach (var cookie in new[] { null, EntraSignInEndpoints.CookieName + "=x" })
        {
            var statuses = new List<HttpStatusCode>();
            for (var i = 0; i < 100; i++)
            {
                using var callback = await SendAsync(HttpMethod.Get, EntraSignIn.CallbackPath, attacker, cookie: cookie);
                statuses.Add(callback.StatusCode);
            }

            Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        }
    }

    [Theory]
    [InlineData("81.2.93.1", "cross-site", false)]
    [InlineData("81.2.93.2", null, true)]
    public async Task Wrong_setup_links_another_page_loads_never_block_the_visitor(string address, string? site, bool block)
    {
        for (var i = 0; i < SecurityRules.BruteForceAttempts; i++)
        {
            using var page = await SendAsync(HttpMethod.Get, "/setup?token=wrong", address, site);
            Assert.Contains("This setup link is not valid", await page.Content.ReadAsStringAsync());
        }

        var counts = _fixture.Services.GetRequiredService<SecuritySignalRecorder>().Current().Where(p => p.Key.Network == address + "/32").ToList();
        var finding = Assert.Single(SecurityRules.Evaluate(new SecurityEvidence(DateTime.UtcNow,
            [.. counts.Select(p => new SignalCount(p.Key.Kind, p.Key.Network, p.Value, p.Value, p.Value, p.Key.Subject == SecuritySignal.CrossSiteSubject))],
            [], [], [], null)));
        Assert.Equal((SecurityIncidentKind.BruteForce, block), (finding.Kind, finding.Block));
    }
}