using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Security;
using Fleeto.Web.Api;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;

/// <summary>The public API wired as ApiFixture wires it, plus a public client address and web's scanner middleware for contrast.</summary>
public sealed class CrossSiteApiFixture : WebFixtureBase
{
    public const string Visitor = "81.2.70.20";

    private WebApplication? _app;

    public CrossSiteApiFixture() : base("web_cross_site_api")
    {
    }

    public HttpClient Client { get; private set; } = null!;

    protected override async Task<IServiceProvider> BuildServicesAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        // Low only so one refusal is cheap to show; the handler is the same at the default of 300.
        builder.Configuration["PublicApi:AddressRequestsPerMinute"] = "25";
        AddServices(builder.Services);
        builder.Services.AddRateLimiter(options => options.RejectionStatusCode = StatusCodes.Status429TooManyRequests);
        builder.Services.AddFleetoPublicApi(builder.Configuration);

        _app = builder.Build();
        // The visitor's address as the forwarded-headers middleware would set it behind the host proxy.
        _app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(Visitor);
            return next(context);
        });
        _app.UseStatusCodePages();
        _app.UseFleetoPublicApiProblems();
        _app.UseRouting();
        _app.UseMiddleware<ScannerDetectionMiddleware>();
        _app.UseRateLimiter();
        _app.MapFleetoPublicApi();
        await _app.StartAsync();
        Client = _app.GetTestClient();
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

[CollectionDefinition(Name)]
public sealed class CrossSiteApiCollection : ICollectionFixture<CrossSiteApiFixture>
{
    public const string Name = "web-cross-site-api";
}

/// <summary>
/// A page on another site can make a visitor's browser call the public API (an &lt;img&gt; on /api/v1/clients). Those calls have no key
/// and can pass the rate limit, and count as cross-site signals: they never get the visitor's address blocked on their own.
/// </summary>
[Collection(CrossSiteApiCollection.Name)]
public sealed class CrossSiteApiSignalTests
{
    private readonly CrossSiteApiFixture _fixture;

    public CrossSiteApiSignalTests(CrossSiteApiFixture fixture) => _fixture = fixture;

    private static HttpRequestMessage CrossSiteImage(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        request.Headers.Add("Sec-Fetch-Mode", "no-cors");
        request.Headers.Add("Sec-Fetch-Dest", "image");
        return request;
    }

    [Fact]
    public async Task Cross_site_calls_without_a_key_and_over_the_limit_are_marked_and_never_block()
    {
        var signals = _fixture.Services.GetRequiredService<SecuritySignalRecorder>();
        var network = CrossSiteApiFixture.Visitor + "/32";
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < SecurityRules.ApiKeyFailures + 7; i++)
        {
            using var request = CrossSiteImage("/api/v1/clients");
            statuses.Add((await _fixture.Client.SendAsync(request)).StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        var counts = signals.Current();
        Assert.True(counts[(SecuritySignalKind.ApiKeyInvalid, network, SecuritySignal.CrossSiteSubject)] >= SecurityRules.ApiKeyFailures);
        Assert.True(counts[(SecuritySignalKind.RateLimited, network, SecuritySignal.CrossSiteSubject)] >= 1);
        Assert.All(counts.Keys, k => Assert.Equal(SecuritySignal.CrossSiteSubject, k.Subject));

        var findings = SecurityRules.Evaluate(new SecurityEvidence(DateTime.UtcNow,
            [.. counts.Select(p => new SignalCount(p.Key.Kind, p.Key.Network, p.Value, p.Value, p.Value, p.Key.Subject == SecuritySignal.CrossSiteSubject))],
            [], [], [], null));
        Assert.False(Assert.Single(findings, f => f.Kind == SecurityIncidentKind.ApiKeyMisuse).Block);
    }
}
