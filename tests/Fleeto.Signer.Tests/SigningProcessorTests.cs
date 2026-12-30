using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Fleeto.Core.Entities;
using Fleeto.Signer.Handlers;
using Fleeto.Signer.Keys;
using Fleeto.Signer.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Fleeto.Signer.Tests;

/// <summary>
/// Guarantees that concurrent signer processes sign each request once, that rate limits leave requests pending or
/// refuse stale enrollments, and that the gateway certificate is only issued to the gateway for the agent host name.
/// </summary>
[Collection(SignerCollection.Name)]
public sealed class SigningProcessorTests
{
    private readonly SignerFixture _fixture;

    public SigningProcessorTests(SignerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Two_signers_processing_the_same_enrollment_sign_it_once()
    {
        var (site, token, tokenRow) = await _fixture.CreateSiteWithTokenAsync(maxUses: null);
        using var secondRing = new SignerKeyRing();
        await _fixture.CreateBootstrapper(_fixture.Database.SignerKey, secondRing).RunAsync();
        var first = _fixture.CreateProcessor();
        var second = _fixture.CreateProcessor(keyRing: secondRing);

        for (var round = 0; round < 5; round++)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = await _fixture.InsertRequestAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null,
                SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), $"WS-RACE-{round}"), "gateway");

            var results = await Task.WhenAll(
                Task.Run(() => first.ProcessRequestAsync(request.Id)),
                Task.Run(() => second.ProcessRequestAsync(request.Id)));

            Assert.Single(results, r => r.Status == ProcessStatus.Completed);
            Assert.Single(results, r => r.Status == ProcessStatus.NothingClaimed);
        }

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(5, await db.Endpoints.CountAsync(e => e.SiteId == site.Id));
        Assert.Equal(5, await db.AgentCertificates.CountAsync(c => c.ClientId == site.ClientId));
        Assert.Equal(5, await db.EnrollmentTokens.Where(t => t.Id == tokenRow.Id).Select(t => t.UseCount).SingleAsync());
    }

    [Fact]
    public async Task Two_signers_draining_a_backlog_together_sign_every_request_once()
    {
        var (site, token, tokenRow) = await _fixture.CreateSiteWithTokenAsync(maxUses: null);
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = await _fixture.InsertRequestAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null,
                SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), $"WS-BACKLOG-{i}"), "gateway");
            ids.Add(request.Id);
        }

        var first = _fixture.CreateProcessor();
        var second = _fixture.CreateProcessor();
        await Task.WhenAll(Task.Run(() => first.ProcessBatchAsync()), Task.Run(() => second.ProcessBatchAsync()));

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var states = await db.SigningRequests.Where(r => ids.Contains(r.Id)).Select(r => r.State).ToListAsync();
        Assert.All(states, s => Assert.Equal(SigningRequestState.Completed, s));
        Assert.Equal(12, await db.Endpoints.CountAsync(e => e.SiteId == site.Id));
        Assert.Equal(12, await db.EnrollmentTokens.Where(t => t.Id == tokenRow.Id).Select(t => t.UseCount).SingleAsync());
    }

    [Fact]
    public async Task A_key_that_enrolled_never_enrolls_again_also_after_its_endpoint_was_deleted()
    {
        var (site, token, _) = await _fixture.CreateSiteWithTokenAsync(maxUses: null);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var payload = SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), "WS-AGAIN");
        Assert.Equal(SigningRequestState.Completed, (await _fixture.ProcessAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null, payload)).State);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.SiteId == site.Id).ExecuteDeleteAsync();
        }

        var again = await _fixture.ProcessAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null, payload);

        Assert.Equal((SigningRequestState.Refused, AgentEnrollmentHandler.KnownKeyReason), (again.State, again.RefusalReason));
    }

    [Fact]
    public async Task What_somebody_waits_for_goes_before_configurations()
    {
        var agent = await _fixture.EnrollAsync("WS-QUEUE");
        var configs = new List<Guid>();
        for (var i = 0; i < SigningRequestProcessor.BatchSize + 5; i++)
        {
            configs.Add((await _fixture.InsertRequestAsync(SigningRequestKind.AgentConfig, agent.ClientId, agent.EndpointId, [], "workers",
                _fixture.Now.AddMinutes(-5))).Id);
        }

        var (site, token, _) = await _fixture.CreateSiteWithTokenAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enrollment = await _fixture.InsertRequestAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null,
            SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), "WS-FIRST"), "gateway");

        await _fixture.CreateProcessor().ProcessBatchAsync();

        Assert.Equal(SigningRequestState.Completed, (await _fixture.LoadRequestAsync(enrollment.Id)).State);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.True(await db.SigningRequests.AnyAsync(r => configs.Contains(r.Id) && r.State == SigningRequestState.Pending));
        await db.SigningRequests.Where(r => configs.Contains(r.Id)).ExecuteDeleteAsync();
    }

    /// <summary>The database accepts dates that .NET cannot read. Such a row is the oldest one, so everything else waits behind it.</summary>
    [Fact]
    public async Task A_request_that_cannot_be_read_fails_and_the_next_one_is_signed()
    {
        var unreadable = await _fixture.InsertRequestAsync(SigningRequestKind.Job, Guid.NewGuid(), Guid.NewGuid(), [], "web");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Database.ExecuteSqlAsync($"UPDATE \"SigningRequests\" SET \"CreatedAt\" = '4000-01-01 BC' WHERE \"Id\" = {unreadable.Id}");
        var (site, token, _) = await _fixture.CreateSiteWithTokenAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enrollment = await _fixture.InsertRequestAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null,
            SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), "WS-BEHIND"), "gateway");

        await _fixture.CreateProcessor().ProcessBatchAsync();

        var states = await db.SigningRequests.Where(r => r.Id == unreadable.Id || r.Id == enrollment.Id).Select(r => new { r.Id, r.State }).ToListAsync();
        await db.SigningRequests.Where(r => r.Id == unreadable.Id).ExecuteDeleteAsync();
        Assert.Equal(SigningRequestState.Failed, states.Single(s => s.Id == unreadable.Id).State);
        Assert.Equal(SigningRequestState.Completed, states.Single(s => s.Id == enrollment.Id).State);
    }

    [Fact]
    public void Refusals_in_the_audit_log_are_bounded_and_the_rest_is_counted()
    {
        var limiter = new SigningRateLimiter();
        for (var i = 0; i < SigningRateLimiter.AuditedRefusals; i++)
        {
            Assert.True(limiter.MayAuditRefusal(_fixture.Now, out _));
        }

        Assert.False(limiter.MayAuditRefusal(_fixture.Now, out _));
        Assert.False(limiter.MayAuditRefusal(_fixture.Now, out _));
        Assert.True(limiter.MayAuditRefusal(_fixture.Now.AddMinutes(1), out var notRecorded));
        Assert.Equal(2, notRecorded);
    }

    [Fact]
    public void A_clock_that_is_set_back_never_leaves_the_limits_used_up()
    {
        var limiter = new SigningRateLimiter(new Dictionary<SigningRequestKind, int> { [SigningRequestKind.Job] = 1 });
        var endpoint = Guid.NewGuid();
        var ahead = _fixture.Now.AddDays(30);
        Assert.True(limiter.TryAcquire(SigningRequestKind.Job, ahead));
        Assert.False(limiter.TryAcquire(SigningRequestKind.Job, ahead));
        for (var i = 0; i < SigningRateLimiter.EndpointLimit; i++)
        {
            limiter.Count(SigningRequestKind.AgentRenewal, endpoint, ahead);
        }

        for (var i = 0; i <= SigningRateLimiter.AuditedRefusals; i++)
        {
            limiter.MayAuditRefusal(ahead, out _);
        }

        Assert.False(limiter.HasRoomFor(SigningRequestKind.AgentRenewal, endpoint, ahead));
        Assert.True(limiter.TryAcquire(SigningRequestKind.Job, _fixture.Now));
        Assert.False(limiter.TryAcquire(SigningRequestKind.Job, _fixture.Now));
        Assert.True(limiter.HasRoomFor(SigningRequestKind.AgentRenewal, endpoint, _fixture.Now));
        Assert.True(limiter.MayAuditRefusal(_fixture.Now, out _));
    }

    [Fact]
    public async Task Rate_limited_configuration_request_stays_pending_until_capacity_returns()
    {
        var agent = await _fixture.EnrollAsync("WS-RATE-CONFIG");
        var limited = _fixture.CreateProcessor(new SigningRateLimiter(new Dictionary<SigningRequestKind, int> { [SigningRequestKind.AgentConfig] = 0 }));
        var request = await _fixture.InsertRequestAsync(SigningRequestKind.AgentConfig, agent.ClientId, agent.EndpointId, [], "workers");

        var result = await limited.ProcessRequestAsync(request.Id);

        Assert.Equal(ProcessStatus.RateLimited, result.Status);
        Assert.Equal(SigningRequestState.Pending, (await _fixture.LoadRequestAsync(request.Id)).State);

        Assert.Equal(ProcessStatus.Completed, (await _fixture.CreateProcessor().ProcessRequestAsync(request.Id)).Status);
    }

    [Fact]
    public async Task Rate_limited_enrollment_older_than_a_minute_is_refused()
    {
        var (site, token, _) = await _fixture.CreateSiteWithTokenAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var limits = new Dictionary<SigningRequestKind, int> { [SigningRequestKind.AgentEnrollment] = 0 };
        var limited = _fixture.CreateProcessor(new SigningRateLimiter(limits));
        var payload = SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), "WS-RATE-ENROLL");

        var fresh = await _fixture.InsertRequestAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null, payload, "gateway");
        Assert.Equal(ProcessStatus.RateLimited, (await limited.ProcessRequestAsync(fresh.Id)).Status);

        var stale = await _fixture.InsertRequestAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null, payload, "gateway",
            _fixture.Now.AddSeconds(-90));
        Assert.Equal(ProcessStatus.Refused, (await limited.ProcessRequestAsync(stale.Id)).Status);
        Assert.Equal(SigningRequestProcessor.TooManyRequestsReason, (await _fixture.LoadRequestAsync(stale.Id)).RefusalReason);

        // Leave nothing pending for other tests.
        Assert.Equal(ProcessStatus.Completed, (await _fixture.CreateProcessor().ProcessRequestAsync(fresh.Id)).Status);
    }

    [Theory]
    [InlineData(SigningRequestKind.AgentEnrollment)]
    [InlineData(SigningRequestKind.AgentRenewal)]
    [InlineData(SigningRequestKind.AgentRecovery)]
    [InlineData(SigningRequestKind.WatchdogCertificate)]
    public async Task An_old_rate_limited_certificate_request_is_refused_and_never_holds_up_the_other_kinds(SigningRequestKind kind)
    {
        var agent = await _fixture.EnrollAsync("WS-RATE-OLD");
        var old = await _fixture.InsertRequestAsync(kind, agent.ClientId, agent.EndpointId, [], "gateway", _fixture.Now.AddSeconds(-90));
        var config = await _fixture.InsertRequestAsync(SigningRequestKind.AgentConfig, agent.ClientId, agent.EndpointId, [], "workers");
        var limits = new Dictionary<SigningRequestKind, int> { [kind] = 0, [SigningRequestKind.AgentConfig] = 1000 };

        await _fixture.CreateProcessor(new SigningRateLimiter(limits)).ProcessBatchAsync();

        var refused = await _fixture.LoadRequestAsync(old.Id);
        var signed = await _fixture.LoadRequestAsync(config.Id);
        // Leave nothing pending for other tests.
        await _fixture.CreateProcessor().ProcessRequestAsync(old.Id);
        await _fixture.CreateProcessor().ProcessRequestAsync(config.Id);
        Assert.Equal(SigningRequestState.Refused, refused.State);
        Assert.Equal(SigningRequestProcessor.TooManyRequestsReason, refused.RefusalReason);
        Assert.Equal(SigningRequestState.Completed, signed.State);
    }

    [Fact]
    public async Task Requests_that_wait_for_their_limit_do_not_hold_up_other_kinds()
    {
        var agent = await _fixture.EnrollAsync("WS-RATE-OTHERS");
        var (site, token, _) = await _fixture.CreateSiteWithTokenAsync();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var waiting = await _fixture.InsertRequestAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null,
            SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), "WS-RATE-WAITS"), "gateway");
        var others = new List<Guid>();
        for (var i = 0; i < SigningRequestProcessor.BatchSize * 3; i++)
        {
            others.Add((await _fixture.InsertRequestAsync(SigningRequestKind.AgentConfig, agent.ClientId, agent.EndpointId, [], "workers")).Id);
        }

        var limits = new Dictionary<SigningRequestKind, int> { [SigningRequestKind.AgentEnrollment] = 0, [SigningRequestKind.AgentConfig] = 1000 };
        using var ring = new SignerKeyRing();
        using var service = new SigningService(_fixture.CreateBootstrapper(_fixture.Database.SignerKey, ring),
            _fixture.CreateProcessor(new SigningRateLimiter(limits), ring), _fixture.Database.Bus,
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<SigningService>.Instance);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await service.StartAsync(CancellationToken.None);
        try
        {
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            while (await db.SigningRequests.AnyAsync(r => others.Contains(r.Id) && r.State == SigningRequestState.Pending) &&
                   elapsed.Elapsed < TimeSpan.FromMinutes(1))
            {
                await Task.Delay(50);
            }

            // Each batch that met the waiting request used to cost a pause.
            Assert.InRange(elapsed.Elapsed, TimeSpan.Zero, SigningService.RateLimitBackoff * 1.8);
            Assert.Equal(SigningRequestState.Pending, (await _fixture.LoadRequestAsync(waiting.Id)).State);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        // Leave nothing pending for other tests.
        Assert.Equal(ProcessStatus.Completed, (await _fixture.CreateProcessor().ProcessRequestAsync(waiting.Id)).Status);
    }

    [Fact]
    public void Rate_limiter_allows_the_limit_per_minute_and_frees_slots_as_the_window_slides()
    {
        var limiter = new SigningRateLimiter(new Dictionary<SigningRequestKind, int> { [SigningRequestKind.GatewayCertificate] = 2 });
        var start = new DateTime(2026, 9, 14, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(limiter.TryAcquire(SigningRequestKind.GatewayCertificate, start));
        Assert.True(limiter.TryAcquire(SigningRequestKind.GatewayCertificate, start.AddSeconds(30)));
        Assert.False(limiter.TryAcquire(SigningRequestKind.GatewayCertificate, start.AddSeconds(59)));
        Assert.True(limiter.TryAcquire(SigningRequestKind.GatewayCertificate, start.AddSeconds(60)));
        Assert.False(limiter.TryAcquire(SigningRequestKind.AgentConfig, start));
    }

    [Theory]
    [InlineData(SigningRequestKind.AgentRenewal)]
    [InlineData(SigningRequestKind.WatchdogCertificate)]
    public async Task One_endpoint_never_uses_up_the_certificate_requests_of_the_others(SigningRequestKind kind)
    {
        var busy = await _fixture.EnrollAsync("WS-RATE-BUSY");
        var other = await _fixture.EnrollAsync("WS-RATE-QUIET");
        // Room for the share of one endpoint and one request more.
        var limiter = new SigningRateLimiter(new Dictionary<SigningRequestKind, int> { [kind] = SigningRateLimiter.EndpointLimit + 1 });
        var processor = _fixture.CreateProcessor(limiter);
        SigningRequest? last = null;
        for (var i = 0; i < SigningRateLimiter.EndpointLimit + 5; i++)
        {
            last = await _fixture.InsertRequestAsync(kind, busy.ClientId, busy.EndpointId, [], "gateway");
            Assert.Equal(ProcessStatus.Refused, (await processor.ProcessRequestAsync(last.Id)).Status);
        }

        // Refused at once, not left waiting, and the slot of the other endpoint is still there.
        Assert.Equal(SigningRequestProcessor.TooManyRequestsReason, (await _fixture.LoadRequestAsync(last!.Id)).RefusalReason);
        var request = await _fixture.InsertRequestAsync(kind, other.ClientId, other.EndpointId, [], "gateway");
        await processor.ProcessRequestAsync(request.Id);
        var answered = await _fixture.LoadRequestAsync(request.Id);
        Assert.Equal(SigningRequestState.Refused, answered.State);
        Assert.NotEqual(SigningRequestProcessor.TooManyRequestsReason, answered.RefusalReason);

        Assert.True(limiter.HasRoomFor(kind, busy.EndpointId, _fixture.Now + SigningRateLimiter.EndpointWindow));
    }

    [Fact]
    public async Task Gateway_certificate_is_issued_for_the_agent_host_name_with_a_24_hour_lifetime()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var request = await _fixture.ProcessAsync(SigningRequestKind.GatewayCertificate, null, null, SignerFixture.Csr(key), "gateway");

        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.NotNull(request.Result);
        Assert.True(_fixture.ChainsToCa(request.Result, _fixture.KeyRing.CaCertificateDer));
        using var certificate = X509CertificateLoader.LoadCertificate(request.Result);
        var san = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Equal(["agents.rmm.test.example"], san.EnumerateDnsNames());
        Assert.True(certificate.NotAfter.ToUniversalTime() - certificate.NotBefore.ToUniversalTime() <= TimeSpan.FromHours(24).Add(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Gateway_certificate_requested_by_another_component_is_refused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var request = await _fixture.ProcessAsync(SigningRequestKind.GatewayCertificate, null, null, SignerFixture.Csr(key), "workers");

        Assert.Equal(SigningRequestState.Refused, request.State);
        Assert.Equal(GatewayCertificateHandler.WrongRequesterReason, request.RefusalReason);
        Assert.Null(request.Result);
    }

    [Fact]
    public async Task Tests_run_the_signer_with_the_least_privilege_signer_role()
    {
        await using var db = _fixture.SignerDbFactory.CreateSystem();

        // Data keys are wrapped by the root key the signer must never use; audit entries are write-only for it.
        var dataKeys = await Assert.ThrowsAsync<PostgresException>(() => db.DataKeys.CountAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, dataKeys.SqlState);
        var audit = await Assert.ThrowsAsync<PostgresException>(() => db.AuditEntries.CountAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, audit.SqlState);
    }

    [Fact]
    public void Gateway_remote_address_is_taken_from_requested_by_only_when_it_is_an_ip_address()
    {
        Assert.Equal("203.0.113.7", SigningRequestProcessor.IpAddressFrom("gateway:203.0.113.7"));
        Assert.Equal("2001:db8::1", SigningRequestProcessor.IpAddressFrom("gateway:2001:db8::1"));
        Assert.Null(SigningRequestProcessor.IpAddressFrom("gateway:<script>"));
        Assert.Null(SigningRequestProcessor.IpAddressFrom("workers"));
    }
}
