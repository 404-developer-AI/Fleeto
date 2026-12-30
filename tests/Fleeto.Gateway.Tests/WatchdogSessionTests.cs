using System.Security.Cryptography;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Gateway.Releases;
using Fleeto.Gateway.Tls;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol.Agent.V1;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Endpoint = Fleeto.Core.Entities.Endpoint;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// Guarantees of the watchdog and agent updates in the gateway (0.2.1): a watchdog certificate opens only a watchdog session and an agent
/// certificate only an agent session; both run side by side; a watchdog session marks the watchdog online, stores the agent service state it
/// reports and never handles agent data; the agent gets a watchdog certificate only for another key; a release is offered only with a valid
/// release signature, following the update ring, pause and release-to-all; binaries are served only to valid certificates and only when
/// they are part of the verified release.
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class WatchdogSessionTests
{
    private readonly GatewayFixture _fixture;

    public WatchdogSessionTests(GatewayFixture fixture)
    {
        _fixture = fixture;
    }

    private static Hello WatchdogHello() => new() { AgentVersion = "0.2.1", Hostname = "WS-TEST", Component = Component.Watchdog };

    private async Task<Endpoint> ReadEndpointAsync(Guid id)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == id);
    }

    [Fact]
    public async Task A_watchdog_session_runs_next_to_the_agent_and_never_handles_agent_data()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        var agentSession = await harness.OpenAsync(endpoint);

        var watchdog = harness.NewSession(new AgentIdentity(endpoint.Id, Guid.NewGuid().ToString("N"), "watchdog-key", DateTime.UtcNow.AddDays(30),
            AgentComponent.Watchdog));
        Assert.True(await harness.Manager.OpenAsync(watchdog, WatchdogHello(), CancellationToken.None));
        Assert.False(agentSession.IsClosing);
        Assert.True(harness.Manager.TryGetWatchdogSession(endpoint.Id, out _));

        var stored = await ReadEndpointAsync(endpoint.Id);
        Assert.True(stored.WatchdogOnline);
        Assert.True(stored.IsOnline);
        Assert.Equal("0.2.1", stored.WatchdogVersion);

        // Agent data from a watchdog certificate is ignored: no acknowledgement, nothing stored.
        GatewayHarness.Drain(watchdog);
        await harness.Manager.HandleAsync(watchdog, new AgentMessage
        {
            CheckResults = new CheckResultBatch { Sequence = 1, Results = { new Fleeto.Protocol.Agent.V1.CheckResult { CheckId = Guid.NewGuid().ToString(), Value = 1 } } }
        }, CancellationToken.None);
        Assert.DoesNotContain(GatewayHarness.Drain(watchdog), m => m.BodyCase == ServerMessage.BodyOneofCase.BatchAck);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            Assert.False(await db.IngestBatches.AnyAsync(b => b.EndpointId == endpoint.Id));
        }

        await harness.Manager.HandleAsync(watchdog, new AgentMessage
        {
            Heartbeat = new Heartbeat { Peer = new PeerStatus { Version = "0.2.0", State = ServiceState.Stopped, Detail = "Access is denied." } }
        }, CancellationToken.None);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var reported = await db.EndpointComponentStates.AsNoTracking().SingleAsync(c => c.EndpointId == endpoint.Id && c.Component == AgentComponent.Agent);
            Assert.Equal(ComponentServiceState.Stopped, reported.ServiceState);
            Assert.Equal("Access is denied.", reported.ServiceDetail);
            Assert.Equal("0.2.0", reported.InstalledVersion);
        }

        await harness.Manager.HandleAsync(watchdog, new AgentMessage
        {
            UpdateStatus = new UpdateStatus { Component = Component.Agent, Version = "0.2.1", State = UpdateState.RolledBack, Detail = "did not connect" }
        }, CancellationToken.None);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var reported = await db.EndpointComponentStates.AsNoTracking().SingleAsync(c => c.EndpointId == endpoint.Id && c.Component == AgentComponent.Agent);
            Assert.Equal(ComponentUpdateState.RolledBack, reported.UpdateState);
            Assert.Equal("0.2.1", reported.UpdateVersion);
        }

        // A wait is stored next to the last result, its end on the gateway clock; the next result clears it.
        await harness.Manager.HandleAsync(watchdog, new AgentMessage
        {
            UpdateStatus = new UpdateStatus
            {
                Component = Component.Agent, Version = "0.2.2", State = UpdateState.Waiting, WaitReason = UpdateWaitReason.NextAttempt, WaitSeconds = 3600
            }
        }, CancellationToken.None);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var reported = await db.EndpointComponentStates.AsNoTracking().SingleAsync(c => c.EndpointId == endpoint.Id && c.Component == AgentComponent.Agent);
            Assert.Equal(ComponentUpdateState.RolledBack, reported.UpdateState);
            Assert.Equal("0.2.2", reported.WaitVersion);
            Assert.Equal(ComponentUpdateWait.NextAttempt, reported.WaitReason);
            Assert.NotNull(reported.WaitAt);
            Assert.Equal(reported.WaitAt!.Value.AddHours(1), reported.WaitUntil!.Value, TimeSpan.FromSeconds(1));
        }

        await harness.Manager.HandleAsync(watchdog, new AgentMessage
        {
            UpdateStatus = new UpdateStatus { Component = Component.Agent, Version = "0.2.2", State = UpdateState.Downloading }
        }, CancellationToken.None);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var reported = await db.EndpointComponentStates.AsNoTracking().SingleAsync(c => c.EndpointId == endpoint.Id && c.Component == AgentComponent.Agent);
            Assert.Equal(ComponentUpdateState.Downloading, reported.UpdateState);
            Assert.Null(reported.WaitReason);
            Assert.Null(reported.WaitVersion);
            Assert.Null(reported.WaitUntil);
        }

        watchdog.Abort("test");
        await harness.Manager.CloseAsync(watchdog);
        stored = await ReadEndpointAsync(endpoint.Id);
        Assert.False(stored.WatchdogOnline);
        Assert.True(stored.IsOnline);
    }

    [Fact]
    public async Task The_signed_in_users_an_agent_reports_are_stored_cleaned_and_a_watchdog_cannot_report_them()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var agent = await harness.OpenAsync(endpoint);
        var users = new SignedInUsers
        {
            Users =
            {
                new SignedInUser { Id = "S-1-5-21-1-1001", Account = @"CONTOSO\jan", Sessions = { new UserSession { Id = "2" }, new UserSession { Id = "1", Console = true } } },
                new SignedInUser { Id = "not a sid", Account = "intruder" },
                new SignedInUser { Id = "S-1-5-21-1-1002", Account = "" }
            }
        };

        await harness.Manager.HandleAsync(agent, new AgentMessage { Heartbeat = new Heartbeat { SignedInUsers = users } }, CancellationToken.None);
        var stored = await ReadEndpointAsync(endpoint.Id);
        Assert.NotNull(stored.SignedInUsersAt);
        var parsed = Core.Domain.SignedInUserRules.Parse(stored.SignedInUsersJson);
        Assert.Equal(["S-1-5-21-1-1001", "S-1-5-21-1-1002"], parsed.Select(u => u.Id));
        Assert.Equal(@"CONTOSO\jan", parsed[0].Account);
        Assert.Equal(2, parsed[0].Sessions.Count);
        // Without an account name the SID is shown.
        Assert.Equal("S-1-5-21-1-1002", parsed[1].Account);

        // A heartbeat without a list leaves the list alone; an empty list means nobody is signed in.
        await harness.Manager.HandleAsync(agent, new AgentMessage { Heartbeat = new Heartbeat() }, CancellationToken.None);
        Assert.Equal(2, Core.Domain.SignedInUserRules.Parse((await ReadEndpointAsync(endpoint.Id)).SignedInUsersJson).Count);
        await harness.Manager.HandleAsync(agent, new AgentMessage { Heartbeat = new Heartbeat { SignedInUsers = new SignedInUsers() } }, CancellationToken.None);
        Assert.Empty(Core.Domain.SignedInUserRules.Parse((await ReadEndpointAsync(endpoint.Id)).SignedInUsersJson));

        var watchdog = harness.NewSession(new AgentIdentity(endpoint.Id, Guid.NewGuid().ToString("N"), "watchdog-key", DateTime.UtcNow.AddDays(30),
            AgentComponent.Watchdog));
        Assert.True(await harness.Manager.OpenAsync(watchdog, WatchdogHello(), CancellationToken.None));
        await harness.Manager.HandleAsync(watchdog, new AgentMessage { Heartbeat = new Heartbeat { SignedInUsers = users } }, CancellationToken.None);
        Assert.Empty(Core.Domain.SignedInUserRules.Parse((await ReadEndpointAsync(endpoint.Id)).SignedInUsersJson));
    }

    [Fact]
    public async Task A_tier_switch_reaches_the_watchdog_session_at_once_also_without_the_agent()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.AgentOnly);
        var agentSession = await harness.OpenAsync(endpoint);
        var watchdog = harness.NewSession(new AgentIdentity(endpoint.Id, Guid.NewGuid().ToString("N"), "watchdog-key", DateTime.UtcNow.AddDays(30),
            AgentComponent.Watchdog));
        Assert.True(await harness.Manager.OpenAsync(watchdog, WatchdogHello(), CancellationToken.None));
        Assert.Equal(EndpointTier.AgentOnly, watchdog.Tier);

        // Switched to managed right after enrollment: remote background must not wait for the periodic catch-up or a watchdog restart.
        await SetTierAsync(endpoint.Id, EndpointTier.Managed);
        await _fixture.Database.Bus.PublishAsync(Core.Interfaces.NotificationChannels.EndpointStatus, endpoint.Id.ToString());
        Assert.Equal(EndpointTier.Managed, agentSession.Tier);
        Assert.Equal(EndpointTier.Managed, watchdog.Tier);

        // With the agent gone the watchdog session still follows a switch back to agent-only.
        agentSession.Abort("test");
        await harness.Manager.CloseAsync(agentSession);
        await SetTierAsync(endpoint.Id, EndpointTier.AgentOnly);
        await _fixture.Database.Bus.PublishAsync(Core.Interfaces.NotificationChannels.EndpointStatus, endpoint.Id.ToString());
        Assert.Equal(EndpointTier.AgentOnly, watchdog.Tier);
    }

    private async Task SetTierAsync(Guid endpointId, EndpointTier tier)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpointId).ExecuteUpdateAsync(s => s.SetProperty(e => e.Tier, tier));
    }

    [Fact]
    public async Task A_certificate_opens_only_the_session_of_its_own_role()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();

        var watchdogAsAgent = harness.NewSession(new AgentIdentity(endpoint.Id, Guid.NewGuid().ToString("N"), "k", DateTime.UtcNow.AddDays(30), AgentComponent.Watchdog));
        Assert.False(await harness.Manager.OpenAsync(watchdogAsAgent, GatewayHarness.Hello(), CancellationToken.None));
        Assert.True(watchdogAsAgent.IsClosing);

        var agentAsWatchdog = harness.NewSession(new AgentIdentity(endpoint.Id, Guid.NewGuid().ToString("N"), "k", DateTime.UtcNow.AddDays(30)));
        Assert.False(await harness.Manager.OpenAsync(agentAsWatchdog, WatchdogHello(), CancellationToken.None));
        Assert.True(agentAsWatchdog.IsClosing);

        Assert.False((await ReadEndpointAsync(endpoint.Id)).WatchdogOnline);
    }

    [Fact]
    public async Task The_agent_gets_a_watchdog_certificate_only_for_a_key_of_its_own()
    {
        using var harness = _fixture.CreateHarness();
        await using var signer = new FakeSigner(_fixture);
        var endpoint = await _fixture.CreateEndpointAsync();
        var agent = await _fixture.IssueAsync(endpoint);
        var session = harness.NewSession(agent.Identity(endpoint.Id));
        Assert.True(await harness.Manager.OpenAsync(session, GatewayHarness.Hello(), CancellationToken.None));

        var refused = await harness.Manager.IssueWatchdogCertificateAsync(session, new WatchdogCertificateRequest { CsrDer = Google.Protobuf.ByteString.CopyFrom(agent.Csr()) }, CancellationToken.None);
        Assert.NotEmpty(refused.WatchdogCertificate.Error);
        Assert.False(refused.WatchdogCertificate.Temporary);

        using var watchdogKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=watchdog", watchdogKey, HashAlgorithmName.SHA256).CreateSigningRequest();
        var issued = await harness.Manager.IssueWatchdogCertificateAsync(session, new WatchdogCertificateRequest { CsrDer = Google.Protobuf.ByteString.CopyFrom(csr) }, CancellationToken.None);
        Assert.Empty(issued.WatchdogCertificate.Error);

        using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(issued.WatchdogCertificate.CertificateDer.ToByteArray());
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        Assert.Equal(AllowListDecision.Accepted, harness.AllowList.Authorize(certificate, out var identity));
        Assert.Equal(AgentComponent.Watchdog, identity!.Role);

        // A watchdog session may not ask for a watchdog certificate itself.
        var watchdog = harness.NewSession(new AgentIdentity(endpoint.Id, identity.Fingerprint, identity.PublicKeyFingerprint, identity.ExpiresAt, AgentComponent.Watchdog));
        Assert.True(await harness.Manager.OpenAsync(watchdog, WatchdogHello(), CancellationToken.None));
        Assert.NotEmpty((await harness.Manager.IssueWatchdogCertificateAsync(watchdog, new WatchdogCertificateRequest { CsrDer = Google.Protobuf.ByteString.CopyFrom(csr) }, CancellationToken.None)).WatchdogCertificate.Error);
    }

    [Fact]
    public async Task A_signer_that_does_not_answer_is_a_temporary_failure_and_a_refusal_is_not()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var agent = await _fixture.IssueAsync(endpoint);
        var session = harness.NewSession(agent.Identity(endpoint.Id));
        Assert.True(await harness.Manager.OpenAsync(session, GatewayHarness.Hello(), CancellationToken.None));
        using var watchdogKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=watchdog", watchdogKey, HashAlgorithmName.SHA256).CreateSigningRequest();

        // No signer runs: the request times out, and the agent retries within minutes.
        var timedOut = await harness.Manager.IssueWatchdogCertificateAsync(session, new WatchdogCertificateRequest { CsrDer = Google.Protobuf.ByteString.CopyFrom(csr) }, CancellationToken.None);
        Assert.NotEmpty(timedOut.WatchdogCertificate.Error);
        Assert.True(timedOut.WatchdogCertificate.Temporary);

        await using var signer = new FakeSigner(_fixture, _ => "The endpoint is not enrolled.");
        var refused = await harness.Manager.IssueWatchdogCertificateAsync(session, new WatchdogCertificateRequest { CsrDer = Google.Protobuf.ByteString.CopyFrom(csr) }, CancellationToken.None);
        Assert.Equal("The endpoint is not enrolled.", refused.WatchdogCertificate.Error);
        Assert.False(refused.WatchdogCertificate.Temporary);
    }

    [Fact]
    public async Task A_release_is_offered_only_with_a_valid_signature_and_follows_the_ring_and_the_controls()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var version = "9.9." + RandomNumberGenerator.GetInt32(1000, 99999);
        var binary = RandomNumberGenerator.GetBytes(4096);
        Directory.CreateDirectory(Path.Combine(harness.BinariesDirectory, "windows-amd64"));
        await File.WriteAllBytesAsync(Path.Combine(harness.BinariesDirectory, "windows-amd64", "fleeto-agent.exe"), binary);
        await File.WriteAllBytesAsync(Path.Combine(harness.BinariesDirectory, "windows-amd64", "fleeto-watchdog.exe"), [1, 2, 3]);
        var manifest = Encoding.UTF8.GetBytes($$"""
            {"formatVersion":1,"version":"{{version}}","agentBinaries":[
              {"component":"agent","platform":"windows","architecture":"amd64","file":"windows-amd64/fleeto-agent.exe","sha256":"{{Convert.ToHexStringLower(SHA256.HashData(binary))}}","size":{{binary.Length}}},
              {"component":"watchdog","platform":"windows","architecture":"amd64","file":"windows-amd64/fleeto-watchdog.exe","sha256":"{{new string('0', 64)}}","size":3}]}
            """);
        await File.WriteAllBytesAsync(Path.Combine(harness.ReleaseDirectory, ReleaseCatalog.ManifestFileName), manifest);

        // A signature from another key: nothing is loaded, nothing is offered.
        var (otherPrivate, _) = Ed25519.GenerateKeyPair();
        await File.WriteAllBytesAsync(Path.Combine(harness.ReleaseDirectory, ReleaseCatalog.ManifestFileName + ".sig"), Ed25519.SignRaw(otherPrivate, manifest));
        Assert.False(await harness.Releases.LoadAsync(CancellationToken.None));
        Assert.Null(harness.Releases.Current);

        await File.WriteAllBytesAsync(Path.Combine(harness.ReleaseDirectory, ReleaseCatalog.ManifestFileName + ".sig"), Ed25519.SignRaw(GatewayHarness.ReleaseKey.Private, manifest));
        Assert.True(await harness.Releases.LoadAsync(CancellationToken.None));
        var release = harness.Releases.Current!;
        Assert.Equal(version, release.Version);
        Assert.True(release.Binaries.ContainsKey("windows-amd64/fleeto-agent.exe"));
        Assert.False(release.Binaries.ContainsKey("windows-amd64/fleeto-watchdog.exe"));
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            Assert.True((await db.AgentReleases.AsNoTracking().SingleAsync(r => r.Version == version)).IsCurrent);
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == "agent_release.installed" && a.TargetId == version));
        }

        // The default policy is on the Standard ring: the release was just installed, so it is offered but not allowed yet.
        var session = await harness.OpenAsync(endpoint);
        var offer = (await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.UpdateOffer)).UpdateOffer;
        Assert.False(offer.UpdateAllowed);
        Assert.Equal(manifest, offer.Manifest.ToByteArray());
        Assert.True(Ed25519.VerifyRaw(GatewayHarness.ReleaseKey.Public, offer.Manifest.ToByteArray(), offer.Signature.ToByteArray()));

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AgentReleases.Where(r => r.Version == version).ExecuteUpdateAsync(s => s.SetProperty(r => r.ReleasedToAllAt, _fixture.Database.Time.GetUtcNow().UtcDateTime));
        }

        await harness.Releases.RefreshControlAsync(CancellationToken.None);
        Assert.True((await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.UpdateOffer)).UpdateOffer.UpdateAllowed);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AgentReleases.Where(r => r.Version == version).ExecuteUpdateAsync(s => s.SetProperty(r => r.PausedAt, _fixture.Database.Time.GetUtcNow().UtcDateTime));
        }

        await harness.Releases.RefreshControlAsync(CancellationToken.None);
        var paused = (await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.UpdateOffer)).UpdateOffer;
        Assert.False(paused.UpdateAllowed);
        Assert.True(paused.Paused);

        // A user rolls the release out again to this endpoint (0.9.0): the offer carries the retry id; an expired one or one of another
        // release is not sent.
        var retryId = Guid.NewGuid();
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.AgentUpdateRetries.Add(new AgentUpdateRetry
            {
                Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Version = "0.0.1", RequestedByUserId = Guid.NewGuid(),
                RequestedByName = "Ann Admin", RequestedAt = now.AddMinutes(-2), ValidUntil = now.AddHours(1)
            });
            await db.SaveChangesAsync();
        }

        await harness.Manager.RefreshUpdateRetriesAsync(CancellationToken.None);
        Assert.DoesNotContain(GatewayHarness.Drain(session), m => m.BodyCase == ServerMessage.BodyOneofCase.UpdateOffer && m.UpdateOffer.RetryId.Length > 0);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.AgentUpdateRetries.Add(new AgentUpdateRetry
            {
                Id = retryId, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Version = version, RequestedByUserId = Guid.NewGuid(),
                RequestedByName = "Ann Admin", RequestedAt = now, ValidUntil = now.AddHours(1)
            });
            await db.SaveChangesAsync();
        }

        // While the release is paused the id stays behind, also for an endpoint that connects now.
        await harness.Manager.RefreshUpdateRetriesAsync(CancellationToken.None);
        harness.Manager.SendOffer(session, force: true);
        var held = (await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.UpdateOffer)).UpdateOffer;
        Assert.Empty(held.RetryId);
        Assert.True(held.Paused);

        // Resumed, outside the ring: the id goes along.
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AgentReleases.Where(r => r.Version == version)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PausedAt, (DateTime?)null).SetProperty(r => r.ReleasedToAllAt, (DateTime?)null));
        }

        await harness.Releases.RefreshControlAsync(CancellationToken.None);
        var retried = (await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.UpdateOffer)).UpdateOffer;
        Assert.Equal(retryId.ToString("D"), retried.RetryId);
        Assert.False(retried.UpdateAllowed);
        Assert.False(retried.Paused);

        // Pausing an endpoint outside the ring changes nothing about update_allowed, but the installers have to hear it.
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AgentReleases.Where(r => r.Version == version).ExecuteUpdateAsync(s => s.SetProperty(r => r.PausedAt, _fixture.Database.Time.GetUtcNow().UtcDateTime));
        }

        await harness.Releases.RefreshControlAsync(CancellationToken.None);
        var pausedAgain = (await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.UpdateOffer)).UpdateOffer;
        Assert.True(pausedAgain.Paused);
        Assert.Empty(pausedAgain.RetryId);

        // Downloads: only with a valid certificate, only files of the verified release.
        var credential = await _fixture.IssueAsync(endpoint);
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        var handler = new ReleaseDownloadHandler(harness.Releases, harness.AllowList, _fixture.Database.Time, Options.Create(harness.Options),
            NullLogger<ReleaseDownloadHandler>.Instance);

        Assert.Equal(StatusCodes.Status401Unauthorized, await DownloadAsync(handler, null, version, "windows-amd64/fleeto-agent.exe"));
        using var certificate = credential.PublicCertificate();
        Assert.Equal(StatusCodes.Status404NotFound, await DownloadAsync(handler, certificate, version, "windows-amd64/fleeto-watchdog.exe"));
        Assert.Equal(StatusCodes.Status404NotFound, await DownloadAsync(handler, certificate, "0.0.1", "windows-amd64/fleeto-agent.exe"));
        Assert.Equal(StatusCodes.Status404NotFound, await DownloadAsync(handler, certificate, version, "../manifest.json"));
        Assert.Equal(StatusCodes.Status200OK, await DownloadAsync(handler, certificate, version, "windows-amd64/fleeto-agent.exe"));
    }

    private static async Task<int> DownloadAsync(ReleaseDownloadHandler handler, System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
        string version, string file)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature { ClientCertificate = certificate });
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(new MemoryStream()));
        await handler.HandleAsync(context, version, file);
        return context.Response.StatusCode;
    }
}
