using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Gateway.Releases;
using Fleeto.Gateway.Tls;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Testing;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// One endpoint, or somebody with a certificate it once had, never uses up what the endpoints of an instance share: connections, places
/// for downloads, and the disk of the database.
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class EndpointLimitTests
{
    private readonly GatewayFixture _fixture;

    public EndpointLimitTests(GatewayFixture fixture)
    {
        _fixture = fixture;
    }

    // ----- Connections -----

    private sealed class Lifetime : IConnectionLifetimeNotificationFeature
    {
        public CancellationToken ConnectionClosedRequested { get; set; }
        public bool CloseRequested { get; private set; }
        public void RequestClose() => CloseRequested = true;
    }

    private sealed class Connections(AgentConnectionGuard guard)
    {
        private readonly TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Task> _tasks = [];

        public int Reached { get; private set; }

        public Lifetime Open(string address, X509Certificate2? certificate)
        {
            var lifetime = new Lifetime();
            var connection = new DefaultConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Parse(address), 50000) };
            connection.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature { ClientCertificate = certificate });
            connection.Features.Set<IConnectionLifetimeNotificationFeature>(lifetime);
            _tasks.Add(guard.OnSecuredAsync(connection, _ =>
            {
                Reached++;
                return _hold.Task;
            }));
            return lifetime;
        }

        public Task EndAsync()
        {
            _hold.TrySetResult();
            return Task.WhenAll(_tasks);
        }
    }

    private Connections Guarded(GatewayHarness harness)
    {
        var options = Options.Create(harness.Options);
        var list = new IpBlockList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<IpBlockList>.Instance);
        return new Connections(new AgentConnectionGuard(list, new SecuritySignalRecorder("gateway", _fixture.Database.Time),
            new ProxyProtocolMiddleware(options, NullLogger<ProxyProtocolMiddleware>.Instance), options, harness.AllowList));
    }

    [Fact]
    public async Task A_revoked_or_expired_certificate_counts_as_none_and_a_valid_one_does_not()
    {
        using var harness = _fixture.CreateHarness(o => o.MaxConnectionsWithoutCertificatePerLine = 2);
        var endpoint = await _fixture.CreateEndpointAsync();
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        using var revoked = (await _fixture.IssueAsync(endpoint, revokedAt: now)).PublicCertificate();
        using var expired = (await _fixture.IssueAsync(endpoint, expiresAt: now.AddMinutes(-1))).PublicCertificate();
        using var valid = (await _fixture.IssueAsync(endpoint)).PublicCertificate();
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        var connections = Guarded(harness);

        for (var i = 0; i < 5; i++)
        {
            connections.Open("81.2.69.20", revoked);
            connections.Open("81.2.69.21", expired);
        }

        Assert.Equal(4, connections.Reached);

        // The agents behind the same address still get in.
        for (var i = 0; i < 5; i++)
        {
            connections.Open("81.2.69.20", valid);
        }

        Assert.Equal(9, connections.Reached);
        await connections.EndAsync();
    }

    [Fact]
    public async Task One_endpoint_has_a_limited_number_of_connections_whatever_its_address_or_certificate()
    {
        using var harness = _fixture.CreateHarness(o => o.MaxConnectionsPerEndpoint = 3);
        var endpoint = await _fixture.CreateEndpointAsync();
        using var agent = (await _fixture.IssueAsync(endpoint)).PublicCertificate();
        using var watchdog = (await _fixture.IssueAsync(endpoint, role: AgentComponent.Watchdog)).PublicCertificate();
        using var other = (await _fixture.IssueAsync(await _fixture.CreateEndpointAsync())).PublicCertificate();
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        var connections = Guarded(harness);

        for (var i = 1; i <= 5; i++)
        {
            connections.Open($"81.2.69.{i}", i % 2 == 0 ? watchdog : agent);
        }

        Assert.Equal(3, connections.Reached);
        connections.Open("81.2.69.1", other);
        Assert.Equal(4, connections.Reached);
        await connections.EndAsync();

        // Closed connections give their place back.
        connections.Open("81.2.69.1", agent);
        Assert.Equal(5, connections.Reached);
    }

    [Fact]
    public async Task Revoking_a_certificate_ends_every_connection_that_uses_it()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        using var certificate = credential.PublicCertificate();
        using var other = (await _fixture.IssueAsync(await _fixture.CreateEndpointAsync())).PublicCertificate();
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        var connections = Guarded(harness);
        var first = connections.Open("81.2.69.30", certificate);
        var second = connections.Open("81.2.69.31", other);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AgentCertificates.Where(c => c.Fingerprint == credential.Issued.Fingerprint)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, _fixture.Database.Time.GetUtcNow().UtcDateTime));
        }

        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None, endpoint.Id));

        Assert.True(first.CloseRequested);
        Assert.False(second.CloseRequested);
        await connections.EndAsync();
    }

    // ----- Downloads -----

    /// <summary>A reader that takes nothing: every write waits until the download is cancelled or the reader is released.</summary>
    private sealed class StalledStream(HttpResponse response) : MemoryStream
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (response.StatusCode != StatusCodes.Status200OK)
            {
                return;
            }

            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private static (Task<int> Status, StalledStream Body) Download(ReleaseDownloadHandler handler, X509Certificate2 certificate, string version)
    {
        var context = new DefaultHttpContext();
        var body = new StalledStream(context.Response);
        context.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature { ClientCertificate = certificate });
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));
        async Task<int> RunAsync()
        {
            await handler.HandleAsync(context, version, "windows-amd64/fleeto-agent.exe");
            return context.Response.StatusCode;
        }

        return (RunAsync(), body);
    }

    [Fact]
    public async Task A_slow_reader_never_keeps_the_places_for_downloads_from_other_endpoints()
    {
        using var harness = _fixture.CreateHarness(o => o.MaxConcurrentDownloads = 3);
        var version = TestReleases.Install(harness, "windows-amd64/fleeto-agent.exe");
        Assert.True(await harness.Releases.LoadAsync(CancellationToken.None));
        using var slow = (await _fixture.IssueAsync(await _fixture.CreateEndpointAsync())).PublicCertificate();
        using var other = (await _fixture.IssueAsync(await _fixture.CreateEndpointAsync())).PublicCertificate();
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        var time = new FakeTimeProvider(_fixture.Database.Time.GetUtcNow());
        var handler = new ReleaseDownloadHandler(harness.Releases, harness.AllowList, time, Options.Create(harness.Options),
            NullLogger<ReleaseDownloadHandler>.Instance);

        var running = new[] { Download(handler, slow, version), Download(handler, slow, version) };
        await Task.WhenAll(running.Select(r => r.Body.Started.Task)).WaitAsync(TimeSpan.FromSeconds(10));
        // More of one endpoint at the same time are refused, and do not count for the hour.
        for (var i = 0; i < ReleaseDownloadHandler.MaxDownloadsPerEndpointPerHour; i++)
        {
            var (status, body) = Download(handler, slow, version);
            await Task.WhenAny(status, body.Started.Task).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(status.IsCompleted, "One endpoint got a third place.");
            Assert.Equal(StatusCodes.Status429TooManyRequests, await status);
        }

        var next = Download(handler, other, version);
        await next.Body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        next.Body.Release.SetResult();
        Assert.Equal(StatusCodes.Status200OK, await next.Status.WaitAsync(TimeSpan.FromSeconds(10)));

        // A download that never ends is ended, and gives its place back.
        time.Advance(TimeSpan.FromMinutes(harness.Options.MaxDownloadMinutes + 1));
        await Task.WhenAll(running.Select(r => r.Status)).WaitAsync(TimeSpan.FromSeconds(10));
        var again = Download(handler, slow, version);
        await again.Body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        again.Body.Release.SetResult();
        await again.Status.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_download_that_takes_too_long_breaks_the_connection_of_the_real_server()
    {
        using var harness = _fixture.CreateHarness();
        // Larger than what the buffers of a connection hold, so the server really waits for the reader.
        const int size = 64 * 1024 * 1024;
        var version = TestReleases.Install(harness, "windows-amd64/fleeto-agent.exe", size);
        Assert.True(await harness.Releases.LoadAsync(CancellationToken.None));
        using var certificate = (await _fixture.IssueAsync(await _fixture.CreateEndpointAsync())).PublicCertificate();
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        var time = new FakeTimeProvider(_fixture.Database.Time.GetUtcNow());
        var handler = new ReleaseDownloadHandler(harness.Releases, harness.AllowList, time, Options.Create(harness.Options),
            NullLogger<ReleaseDownloadHandler>.Instance);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Run(async context =>
        {
            context.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature { ClientCertificate = certificate });
            await handler.HandleAsync(context, version, "windows-amd64/fleeto-agent.exe");
            handled.SetResult();
        });
        await app.StartAsync();

        using var client = new HttpClient();
        using var response = await client.GetAsync(app.Urls.Single(), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(size, response.Content.Headers.ContentLength);
        await using var body = await response.Content.ReadAsStreamAsync();
        await Task.Delay(300);
        Assert.False(handled.Task.IsCompleted);

        time.Advance(TimeSpan.FromMinutes(harness.Options.MaxDownloadMinutes + 1));
        await handled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<IOException>(() => body.CopyToAsync(Stream.Null).WaitAsync(TimeSpan.FromSeconds(20)));
    }

    // ----- Signing requests -----

    [Fact]
    public async Task A_certificate_request_larger_than_the_signer_accepts_is_never_stored()
    {
        using var harness = _fixture.CreateHarness(o => o.SigningTimeoutSeconds = 1);
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        var session = await harness.OpenAsync(endpoint, credential);
        using var watchdogKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var small = new CertificateRequest("CN=watchdog", watchdogKey, HashAlgorithmName.SHA256).CreateSigningRequest();

        var signature = await harness.Manager.IssueWatchdogCertificateAsync(session,
            new WatchdogCertificateRequest { CsrDer = ByteString.CopyFrom(small), AgentSignature = ByteString.CopyFrom(new byte[64 * 1024]) },
            CancellationToken.None);
        var csr = await harness.Manager.IssueWatchdogCertificateAsync(session,
            new WatchdogCertificateRequest { CsrDer = ByteString.CopyFrom(LargeCsr(watchdogKey)), AgentSignature = ByteString.CopyFrom(new byte[70]) },
            CancellationToken.None);
        var renewal = await harness.Manager.RenewAsync(session, LargeCsr(credential.Key), CancellationToken.None);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Empty(await db.SigningRequests.Where(r => r.SubjectId == endpoint.Id).Select(r => new { r.Kind, r.Payload.Length }).ToListAsync());
        Assert.NotEmpty(signature.WatchdogCertificate.Error);
        Assert.NotEmpty(csr.WatchdogCertificate.Error);
        Assert.NotEmpty(renewal.RenewCertificate.Error);
    }

    [Fact]
    public async Task One_endpoint_gets_a_limited_number_of_certificate_requests_an_hour_over_all_its_connections()
    {
        using var harness = _fixture.CreateHarness(o => o.MaxCertificateRequestsPerEndpointPerHour = 3);
        await using var signer = new FakeSigner(_fixture, _ => "Refused by the test.");
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        var renewal = new CertificateRequest("CN=agent", credential.Key, HashAlgorithmName.SHA256).CreateSigningRequest();
        using var watchdogKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var watchdog = new WatchdogCertificateRequest
        {
            CsrDer = ByteString.CopyFrom(new CertificateRequest("CN=watchdog", watchdogKey, HashAlgorithmName.SHA256).CreateSigningRequest()),
            AgentSignature = ByteString.CopyFrom(new byte[70])
        };

        async Task<int> StoredAsync(Guid endpointId, SigningRequestKind kind)
        {
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            return await db.SigningRequests.CountAsync(r => r.SubjectId == endpointId && r.Kind == kind);
        }

        var last = new ServerMessage();
        for (var i = 0; i < 5; i++)
        {
            var session = await harness.OpenAsync(endpoint, credential);
            Assert.NotEmpty((await harness.Manager.RenewAsync(session, renewal, CancellationToken.None)).RenewCertificate.Error);
            last = await harness.Manager.IssueWatchdogCertificateAsync(session, watchdog, CancellationToken.None);
            await harness.Manager.CloseAsync(session);
        }

        Assert.True(last.WatchdogCertificate.Temporary);
        Assert.Equal(3, await StoredAsync(endpoint.Id, SigningRequestKind.AgentRenewal));
        Assert.Equal(3, await StoredAsync(endpoint.Id, SigningRequestKind.WatchdogCertificate));

        var neighbour = await _fixture.CreateEndpointAsync();
        var other = await _fixture.IssueAsync(neighbour);
        await harness.Manager.RenewAsync(await harness.OpenAsync(neighbour, other),
            new CertificateRequest("CN=agent", other.Key, HashAlgorithmName.SHA256).CreateSigningRequest(), CancellationToken.None);
        Assert.Equal(1, await StoredAsync(neighbour.Id, SigningRequestKind.AgentRenewal));

        _fixture.Database.Time.Advance(TimeSpan.FromHours(1));
        await harness.Manager.RenewAsync(await harness.OpenAsync(endpoint, credential), renewal, CancellationToken.None);
        Assert.Equal(4, await StoredAsync(endpoint.Id, SigningRequestKind.AgentRenewal));
    }

    private static byte[] LargeCsr(ECDsa key)
    {
        var request = new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509Extension("1.3.6.1.4.1.99999.1", new byte[InputText.MaxCsrBytes], false));
        return request.CreateSigningRequest();
    }

    // ----- Storage -----

    private static AgentMessage Batch(ulong sequence, int outputBytes) => new()
    {
        CheckResults = new CheckResultBatch
        {
            Sequence = sequence,
            Results = { new Protocol.Agent.V1.CheckResult { CheckId = Guid.NewGuid().ToString("D"), Value = 1, ScriptOutput = new ScriptOutput { Stdout = new string('x', outputBytes) } } }
        }
    };

    [Fact]
    public async Task Check_results_above_the_daily_limit_of_an_endpoint_are_acknowledged_recorded_once_and_not_stored()
    {
        using var harness = _fixture.CreateHarness(o => o.MaxStoredBytesPerEndpointPerDay = 24_000);
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        var neighbour = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        var session = await harness.OpenAsync(endpoint);
        for (ulong i = 1; i <= 10; i++)
        {
            await harness.Manager.HandleAsync(session, Batch(i, 5_000), CancellationToken.None);
        }

        var acks = GatewayHarness.Drain(session).Count(m => m.BodyCase == ServerMessage.BodyOneofCase.BatchAck);
        await harness.Manager.HandleAsync(await harness.OpenAsync(neighbour), Batch(1, 5_000), CancellationToken.None);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(10, acks);
        Assert.Equal(4, await db.CheckResults.CountAsync(r => r.EndpointId == endpoint.Id));
        Assert.Equal(4, await db.IngestBatches.CountAsync(b => b.EndpointId == endpoint.Id));
        Assert.Equal(1, await db.CheckResults.CountAsync(r => r.EndpointId == neighbour.Id));
        var audit = Assert.Single(await db.AuditEntries.Where(a => a.TargetId == endpoint.Id.ToString() && a.Action == "endpoint.storage_limit").ToListAsync());
        Assert.Equal(endpoint.ClientId, audit.ClientId);

        // A batch that is sent again is not stored twice and takes nothing of the limit.
        var other = await harness.OpenAsync(await _fixture.CreateEndpointAsync(EndpointTier.Managed));
        for (var i = 0; i < 10; i++)
        {
            await harness.Manager.HandleAsync(other, Batch(1, 5_000), CancellationToken.None);
        }

        await harness.Manager.HandleAsync(other, Batch(2, 5_000), CancellationToken.None);
        Assert.Equal(2, await db.CheckResults.CountAsync(r => r.EndpointId == other.EndpointId));

        // The next day it stores again.
        _fixture.Database.Time.Advance(TimeSpan.FromHours(24));
        await harness.Manager.HandleAsync(session, Batch(11, 5_000), CancellationToken.None);
        Assert.Equal(5, await db.CheckResults.CountAsync(r => r.EndpointId == endpoint.Id));
    }

    [Fact]
    public async Task An_endpoint_that_keeps_reconnecting_writes_a_limited_number_of_events_and_its_online_state_stays_true()
    {
        using var harness = _fixture.CreateHarness(o => o.MaxConnectionEventsPerEndpointPerDay = 6);
        var endpoint = await _fixture.CreateEndpointAsync();
        for (var i = 0; i < 10; i++)
        {
            var session = await harness.OpenAsync(endpoint);
            await harness.Manager.CloseAsync(session);
        }

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(6, await db.EndpointEvents.CountAsync(e => e.EndpointId == endpoint.Id));
        Assert.False((await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id)).IsOnline);
        await harness.OpenAsync(endpoint);
        Assert.True((await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id)).IsOnline);
    }
}
