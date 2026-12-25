using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Gateway.Tls;
using Fleeto.Infrastructure.Security;
using Fleeto.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// The relay port is reachable on the address of the web UI, so a page on another site can make a visitor's browser send a request to it
/// (an &lt;img src="https://fqdn/relay/..."&gt;). Such a request counts as cross-site and never gets the visitor blocked on its own.
/// </summary>
public sealed class GatewayCrossSiteSignalTests
{
    private const string EdgeGateway = "10.211.7.1";
    private const string Visitor = "81.2.70.10";

    private static (GatewayScannerMiddleware Middleware, SecuritySignalRecorder Signals) Build(Func<HttpContext, Task>? next = null)
    {
        var options = Options.Create(new GatewayOptions
        {
            RelayPort = 8082,
            HealthPort = 8081,
            ProxyProtocol = new ProxyProtocolOptions { Enabled = true, TrustedNetworks = [EdgeGateway + "/32"] }
        });
        var list = new IpBlockList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<IpBlockList>.Instance);
        list.Load([], []);
        var signals = new SecuritySignalRecorder("gateway", new FakeTimeProvider(DateTimeOffset.UtcNow));
        var guard = new AgentConnectionGuard(list, signals, new ProxyProtocolMiddleware(options, NullLogger<ProxyProtocolMiddleware>.Instance), options, new CertificateAllowList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<CertificateAllowList>.Instance));
        var middleware = new GatewayScannerMiddleware(c => next is null ? Task.CompletedTask : next(c), signals, guard, options);
        return (middleware, signals);
    }

    /// <summary>The request a browser sends for &lt;img src="https://fqdn/relay/..."&gt; on another site, as Caddy forwards it.</summary>
    private static DefaultHttpContext CrossSiteImage(string rawTarget)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = 8082;
        context.Connection.RemoteIpAddress = IPAddress.Parse(EdgeGateway);
        context.Connection.RemotePort = 40000;
        context.Features.Get<IHttpRequestFeature>()!.RawTarget = rawTarget;
        var question = rawTarget.IndexOf('?');
        context.Request.Path = question < 0 ? rawTarget : rawTarget[..question];
        context.Request.QueryString = question < 0 ? QueryString.Empty : new QueryString(rawTarget[question..]);
        context.Request.Headers["X-Forwarded-For"] = Visitor;
        context.Request.Headers["Sec-Fetch-Site"] = "cross-site";
        context.Request.Headers["Sec-Fetch-Mode"] = "no-cors";
        context.Request.Headers["Sec-Fetch-Dest"] = "image";
        context.Request.Headers.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36";
        return context;
    }

    [Theory]
    [InlineData("/relay/x?a=%00", SecuritySignalKind.AttackPattern)]
    [InlineData("/relay/does-not-exist", SecuritySignalKind.NotFound)]
    public async Task A_cross_site_request_to_the_relay_is_marked_and_never_blocks(string target, SecuritySignalKind expected)
    {
        var (middleware, signals) = Build(NotFound);
        for (var i = 0; i < SecurityRules.NotFoundRequests; i++)
        {
            await middleware.InvokeAsync(CrossSiteImage(target));
        }

        var count = Assert.Single(signals.Current());
        Assert.Equal((expected, Visitor + "/32", SecuritySignal.CrossSiteSubject), count.Key);
        Assert.False(Assert.Single(SecurityRules.Evaluate(Evidence(signals))).Block);
    }

    [Fact]
    public async Task The_same_request_sent_by_the_caller_itself_still_blocks()
    {
        var (middleware, signals) = Build(NotFound);
        var context = CrossSiteImage("/relay/x?a=%00");
        context.Request.Headers.Remove("Sec-Fetch-Site");
        context.Request.Headers.Remove("Sec-Fetch-Mode");

        await middleware.InvokeAsync(context);

        Assert.True(Assert.Single(SecurityRules.Evaluate(Evidence(signals))).Block);
    }

    [Theory]
    [InlineData("https://evil.example", false)]
    [InlineData("https://rmm.example.com", true)]
    public async Task A_web_socket_of_another_page_without_fetch_metadata_never_blocks(string origin, bool block)
    {
        var (middleware, signals) = Build(NotFound);
        var context = CrossSiteImage("/relay/x?a=%00");
        context.Request.Headers.Remove("Sec-Fetch-Site");
        context.Request.Headers.Remove("Sec-Fetch-Mode");
        context.Request.Host = new HostString("rmm.example.com");
        context.Request.Headers.Origin = origin;

        await middleware.InvokeAsync(context);

        Assert.Equal(block, Assert.Single(SecurityRules.Evaluate(Evidence(signals))).Block);
    }

    private static Task NotFound(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    /// <summary>As the security monitor of the workers maps the stored rows.</summary>
    private static SecurityEvidence Evidence(SecuritySignalRecorder signals) => new(DateTime.UtcNow,
        [.. signals.Current().Select(p => new SignalCount(p.Key.Kind, p.Key.Network, p.Value, p.Value, p.Value,
            p.Key.Subject == SecuritySignal.CrossSiteSubject))],
        [], [], [], null);
}
