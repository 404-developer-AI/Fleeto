using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Gateway.Enrollment;
using Fleeto.Gateway.Remote;
using Fleeto.Gateway.Tls;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Testing;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// The limits of the gateway on callers without a certificate: one enrollment token never takes the share of the others and stores
/// nothing once it can no longer be used, and an IPv6 caller counts with its /64, for enrollment and for the relay of remote sessions.
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class GatewayLimitTests
{
    private readonly GatewayFixture _fixture;

    public GatewayLimitTests(GatewayFixture fixture) => _fixture = fixture;

    // --- Enrollment ------------------------------------------------------------------------------------------------------

    private async Task<Site> SiteAsync() => await _fixture.Database.CreateSiteAsync((await _fixture.Database.CreateClientAsync()).Id);

    private async Task<int> RequestsAsync(Site site)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.SigningRequests.CountAsync(r => r.ClientId == site.ClientId && r.Kind == SigningRequestKind.AgentEnrollment);
    }

    private ServiceProvider Services(GatewayHarness harness) => new ServiceCollection()
        .AddSingleton<TimeProvider>(_fixture.Database.Time)
        .AddSingleton(_fixture.Database.DataSource)
        .AddSingleton(Options.Create(harness.Options))
        .AddSingleton(harness.Signing).AddSingleton(harness.AllowList).AddSingleton(harness.Metrics)
        .AddSingleton<ILogger<EnrollmentHandler>>(NullLogger<EnrollmentHandler>.Instance)
        .AddSingleton<EnrollmentTokenValidator>().AddSingleton<EnrollmentHandler>()
        .BuildServiceProvider();

    private static async Task<int> EnrollAsync(EnrollmentHandler handler, string token, string hostname = "WS-LIMIT", int padding = 0)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var body = TestDatabase.EnrollRequest(token, new EnrollSignedRequest
        {
            Hostname = hostname, AgentVersion = "0.9.1" + new string(' ', padding), Os = new OsInfo { Platform = "windows" },
            CsrDer = ByteString.CopyFrom(new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256).CreateSigningRequest())
        }).ToByteArray();
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        context.Request.ContentType = "application/x-protobuf";
        context.Request.ContentLength = body.Length;
        context.Request.Body = new MemoryStream(body);
        context.Response.Body = new MemoryStream();
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");
        await handler.HandleAsync(context);
        return context.Response.StatusCode;
    }

    [Fact]
    public async Task A_deployment_token_at_its_limit_of_waiting_endpoints_is_refused_before_a_request_is_stored()
    {
        var site = await SiteAsync();
        var (token, row) = await _fixture.Database.CreateDeploymentTokenAsync(site, maxPending: 1);
        using var harness = _fixture.CreateHarness(o => o.SigningTimeoutSeconds = 0);
        await using var services = Services(harness);
        var handler = services.GetRequiredService<EnrollmentHandler>();

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, await EnrollAsync(handler, token));
        Assert.Equal(1, await RequestsAsync(site));

        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.AgentOnly);
        await SetApprovalAsync(endpoint.Id, EndpointApprovalState.Pending, row.Id);
        Assert.Equal(StatusCodes.Status401Unauthorized, await EnrollAsync(handler, token));
        Assert.Equal(1, await RequestsAsync(site));

        // Room again as soon as the endpoint no longer waits.
        await SetApprovalAsync(endpoint.Id, EndpointApprovalState.Approved, row.Id);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, await EnrollAsync(handler, token));
        Assert.Equal(2, await RequestsAsync(site));
    }

    private async Task SetApprovalAsync(Guid endpointId, EndpointApprovalState state, Guid tokenId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.IgnoreQueryFilters().Where(e => e.Id == endpointId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.ApprovalState, state).SetProperty(e => e.EnrolledWithTokenId, tokenId));
    }

    [Fact]
    public async Task What_the_signer_always_refuses_is_refused_before_a_request_is_stored()
    {
        var site = await SiteAsync();
        var (token, _) = await _fixture.Database.CreateEnrollmentTokenAsync(site, maxUses: null);
        using var harness = _fixture.CreateHarness(o => o.SigningTimeoutSeconds = 0);
        await using var services = Services(harness);
        var handler = services.GetRequiredService<EnrollmentHandler>();

        Assert.Equal(StatusCodes.Status400BadRequest, await EnrollAsync(handler, token, hostname: ""));
        Assert.Equal(StatusCodes.Status400BadRequest, await EnrollAsync(handler, token, hostname: " \u0007 "));
        // An agent sends about 1 KB.
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, await EnrollAsync(handler, token, padding: 40 * 1024));

        Assert.Equal(0, await RequestsAsync(site));
    }

    [Fact]
    public async Task One_token_never_takes_the_share_of_another()
    {
        var site = await SiteAsync();
        var other = await SiteAsync();
        var (leaked, _) = await _fixture.Database.CreateEnrollmentTokenAsync(site, maxUses: null);
        var (own, _) = await _fixture.Database.CreateEnrollmentTokenAsync(other);
        using var harness = _fixture.CreateHarness(o => o.SigningTimeoutSeconds = 0);
        await using var services = Services(harness);
        var handler = services.GetRequiredService<EnrollmentHandler>();

        var statuses = new List<int>();
        for (var i = 0; i < 150; i++)
        {
            statuses.Add(await EnrollAsync(handler, leaked));
        }

        // Far under the 600 a minute the signer serves for the whole instance.
        Assert.InRange(await RequestsAsync(site), 60, 120);
        Assert.Equal(StatusCodes.Status429TooManyRequests, statuses[^1]);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, await EnrollAsync(handler, own));
        Assert.Equal(1, await RequestsAsync(other));
    }

    [Theory]
    [InlineData("2001:db8:1:2::", true)]
    [InlineData("203.0.113.", false)]
    public async Task The_limit_per_address_counts_an_ipv6_caller_with_its_64(string prefix, bool together)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(new SecuritySignalRecorder("gateway", TimeProvider.System));
        EnrollmentHandler.AddRateLimiting(services, 3);
        await using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseRateLimiter();
        app.Run(_ => Task.CompletedTask);
        var pipeline = app.Build();

        var refused = 0;
        for (var i = 1; i <= 6; i++)
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Connection.RemoteIpAddress = IPAddress.Parse(prefix + i);
            context.SetEndpoint(new Microsoft.AspNetCore.Http.Endpoint(null,
                new EndpointMetadataCollection(new EnableRateLimitingAttribute(EnrollmentHandler.RateLimitPolicy)), "enroll"));
            await pipeline(context);
            refused += context.Response.StatusCode == StatusCodes.Status429TooManyRequests ? 1 : 0;
        }

        Assert.Equal(together ? 3 : 0, refused);
    }

    // --- Relay -----------------------------------------------------------------------------------------------------------

    private const string EdgeGateway = "10.211.7.1";

    private sealed class RelayHost : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _running = [];

        public required GatewayHarness Harness { get; init; }
        public required RemoteRelay Relay { get; init; }
        public required ServiceProvider Services { get; init; }

        /// <summary>Opens a relay WebSocket that never says hello. Returns null while it waits for one, or the status it was refused with.</summary>
        public async Task<int?> OpenAsync(string address)
        {
            var feature = new SilentWebSocketFeature();
            var context = new DefaultHttpContext { RequestServices = Services, RequestAborted = _stop.Token };
            context.Features.Set<IHttpWebSocketFeature>(feature);
            context.Response.Body = new MemoryStream();
            context.Connection.LocalPort = 8082;
            context.Connection.RemoteIpAddress = IPAddress.Parse(EdgeGateway);
            context.Request.Headers.Origin = "https://" + TestDatabase.Fqdn;
            context.Request.Headers["X-Forwarded-For"] = address;
            var running = Relay.HandleBrowserAsync(context, Guid.NewGuid());
            if (await Task.WhenAny(running, feature.Accepted) == feature.Accepted)
            {
                _running.Add(running);
                return null;
            }

            await running;
            return context.Response.StatusCode;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Task.WhenAll(_running);
            await Relay.StopAsync(CancellationToken.None);
            Relay.Dispose();
            Harness.Dispose();
            await Services.DisposeAsync();
        }
    }

    private sealed class SilentWebSocketFeature : IHttpWebSocketFeature
    {
        private readonly TaskCompletionSource _accepted = new();
        public bool IsWebSocketRequest => true;
        public Task Accepted => _accepted.Task;

        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            _accepted.SetResult();
            var stream = new DuplexPipeStream(new Pipe().Reader.AsStream(), Stream.Null);
            return Task.FromResult(WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true }));
        }
    }

    private sealed class DuplexPipeStream(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => write.WriteAsync(buffer, cancellationToken);
    }

    private async Task<RelayHost> RelayAsync()
    {
        var harness = _fixture.CreateHarness(o =>
        {
            o.RelayPort = 8082;
            o.ProxyProtocol = new ProxyProtocolOptions { Enabled = true, TrustedNetworks = [EdgeGateway + "/32"] };
        });
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        var options = Options.Create(harness.Options);
        var proxy = new ProxyProtocolMiddleware(options, NullLogger<ProxyProtocolMiddleware>.Instance);
        var signals = new SecuritySignalRecorder("gateway", TimeProvider.System);
        var list = new IpBlockList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<IpBlockList>.Instance);
        list.Load([], []);
        var services = new ServiceCollection().AddSingleton(signals).AddSingleton(new AgentConnectionGuard(list, signals, proxy, options, new CertificateAllowList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<CertificateAllowList>.Instance))).BuildServiceProvider();
        var relay = new RemoteRelay(harness.Store, harness.Manager, harness.AllowList, proxy, _fixture.Database.Bus, _fixture.Database.Time, options,
            NullLogger<RemoteRelay>.Instance);
        await relay.StartAsync(CancellationToken.None);
        var host = new RelayHost { Harness = harness, Relay = relay, Services = services };
        for (var i = 0; i < 100 && await host.OpenAsync("192.0.2.200") == StatusCodes.Status503ServiceUnavailable; i++)
        {
            await Task.Delay(100);
        }

        return host;
    }

    [Theory]
    [InlineData("2001:db8:1:2::", true)]
    [InlineData("203.0.113.", false)]
    public async Task The_relay_limit_counts_an_ipv6_caller_with_its_64(string prefix, bool together)
    {
        await using var host = await RelayAsync();
        var limit = host.Harness.Options.RelayConnectsPerMinutePerAddress;
        var refused = 0;
        for (var i = 1; i <= limit + 5; i++)
        {
            refused += await host.OpenAsync(prefix + i) == StatusCodes.Status429TooManyRequests ? 1 : 0;
        }

        Assert.Equal(together ? 5 : 0, refused);
    }

    [Fact]
    public async Task Sockets_that_wait_for_a_hello_are_limited_per_48_and_leave_room_for_others()
    {
        await using var host = await RelayAsync();
        var waiting = 0;
        for (var i = 0; i < 300; i++)
        {
            waiting += await host.OpenAsync($"2001:db8:7:{i:x}::1") is null ? 1 : 0;
        }

        Assert.InRange(waiting, 1, 100);
        Assert.Null(await host.OpenAsync("203.0.113.77"));
    }

    [Fact]
    public async Task Sockets_that_wait_for_a_hello_have_a_limit_in_total()
    {
        await using var host = await RelayAsync();
        var waiting = 0;
        for (var i = 0; i < 1200; i++)
        {
            waiting += await host.OpenAsync($"2001:db8:{i + 16:x}:1::1") is null ? 1 : 0;
        }

        Assert.InRange(waiting, 100, 1000);
    }
}
