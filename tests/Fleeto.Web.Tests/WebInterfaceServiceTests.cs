using System.Diagnostics;
using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// The Proxmox and the Synology web interface in web (0.8.0, PROXMOX-WEB.md §3 and §11): only for a managed Proxmox VE host or Synology NAS
/// with a new enough agent and the permission of its kind;
/// opening it writes a claim and a fleeto-connect: link; Fleeto Connect claims it once, within 50 seconds, with its own key and a current
/// version, and only then are the session, the participant and the signing request written; ending it in Fleeto stops the link and marks the
/// connection revoked.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class WebInterfaceServiceTests
{
    private const string Connect = RemoteSessionRules.MinimumConnectVersion;
    private static readonly byte[] SigningKey = Enumerable.Repeat((byte)7, 32).ToArray();
    private readonly WebFixture _fixture;

    public WebInterfaceServiceTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private RemoteSessionService Service => _fixture.Services.GetRequiredService<RemoteSessionService>();

    private async Task<(Endpoint Endpoint, Caller Technician)> ProxmoxAsync(string osName = "Proxmox VE 8.4.1 (Debian GNU/Linux 12 (bookworm))",
        string agentVersion = RemoteSessionRules.MinimumProxmoxAgentVersion)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "PVE-01", EndpointClass.Server);
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, osName)
                .SetProperty(e => e.AgentVersion, agentVersion).SetProperty(e => e.IsOnline, true));
            db.AgentCertificates.Add(new AgentCertificate
            {
                Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Fingerprint = Guid.NewGuid().ToString("N"),
                PublicKeyFingerprint = "c3".PadRight(64, '0'), SerialNumber = "3", Role = AgentComponent.Agent, IssuedAt = now, ExpiresAt = now.AddDays(90)
            });
            if (!await db.InstanceSigningKeys.AnyAsync(k => k.Id == "key"))
            {
                db.InstanceSigningKeys.Add(new InstanceSigningKey { Id = "key", PublicKey = SigningKey, EncryptedPrivateKey = [1], CreatedAt = now, RetiredAt = now });
            }

            await db.SaveChangesAsync();
        }

        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, displayName: "Tess Tech");
        return (endpoint, new Caller(user.Id, "Tess Tech", "tess@example.com", [FleetoRoles.Technician], SystemClientScope.Instance, "198.51.100.7"));
    }

    private static readonly TimeSpan SignerPatience = TimeSpan.FromMinutes(1);

    /// <summary>The service waits for the signer on the clock of the test, which stands still: without this limit a test could wait forever.</summary>
    private static readonly TimeSpan ClaimPatience = TimeSpan.FromMinutes(2);

    /// <summary>Plays fleeto-signer for the participant of a claim.</summary>
    private async Task SignAsync(Guid participantId)
    {
        // A slow computer is not a failure, so the limit is wide.
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < SignerPatience)
        {
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            var participant = await db.RemoteSessionParticipants.FirstOrDefaultAsync(p => p.Id == participantId && p.State == RemoteParticipantState.Requested);
            if (participant is not null)
            {
                participant.State = RemoteParticipantState.Signed;
                participant.TokenPayload = [1, 2, 3];
                participant.TokenSignature = [4, 5, 6];
                participant.SigningKeyId = "key";
                await db.SaveChangesAsync();
                var request = await db.SigningRequests.FirstAsync(r => r.SubjectId == participant.Id);
                await _fixture.Database.Bus.PublishAsync(NotificationChannels.SigningResults, request.Id.ToString());
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("No signing request appeared for the claim.");
    }

    private static string ClaimOf(string link) => Uri.UnescapeDataString(link[(link.IndexOf("claim=", StringComparison.Ordinal) + 6)..]);

    [Fact]
    public async Task A_claim_of_fleeto_connect_becomes_the_session_with_its_key_once()
    {
        var (endpoint, technician) = await ProxmoxAsync();
        var start = await Service.StartWebInterfaceAsync(technician, endpoint.Id, RemoteSessionKind.ProxmoxWeb, "Storage of the cluster");
        Assert.True(start.Success, start.Problem);
        Assert.StartsWith($"fleeto-connect://open?instance=rmm.test.example&claim={start.Value!.ClaimId:D}.", start.Value.Link);
        Assert.Equal(WebInterfaceProgressState.WaitingForConnect, (await Service.GetWebInterfaceProgressAsync(technician, start.Value.ClaimId))!.State);

        var claim = ClaimOf(start.Value.Link);
        var key = RandomNumberGenerator.GetBytes(32);
        var signer = SignAsync(start.Value.ClaimId);
        var ticket = await Service.ClaimWebInterfaceAsync(claim, key, Connect, "windows/amd64", "198.51.100.8").WaitAsync(ClaimPatience);
        await signer;

        Assert.True(ticket.Success, ticket.Problem);
        Assert.Equal(start.Value.ClaimId, ticket.Value!.ParticipantId);
        Assert.Equal($"wss://rmm.test.example/relay/v1/sessions/{start.Value.ClaimId:D}", ticket.Value.RelayUrl);
        // The key Fleeto Connect pins the first time; the endpoint, its keys and the user are in the signed token only.
        Assert.Equal(("key", Convert.ToBase64String(SigningKey)), (ticket.Value.KeyId, ticket.Value.SigningKey));
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var participant = await db.RemoteSessionParticipants.AsNoTracking().SingleAsync(p => p.Id == start.Value.ClaimId);
            Assert.Equal(key, participant.BrowserPublicKey);
            Assert.Equal(technician.UserId, participant.UserId);
            var session = await db.RemoteSessions.AsNoTracking().SingleAsync(s => s.Id == participant.SessionId);
            Assert.Equal((RemoteSessionKind.ProxmoxWeb, AgentComponent.Agent, (int?)null, "Storage of the cluster"),
                (session.Kind, session.Component, session.WindowsSessionId, session.Reason));
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.RemoteSessionClaimed && a.TargetId == session.Id.ToString()));
            var stored = await db.RemoteSessionClaims.AsNoTracking().SingleAsync(c => c.Id == start.Value.ClaimId);
            Assert.Equal(("198.51.100.8", $"Fleeto Connect {Connect} (windows/amd64)"), (stored.ClaimedFrom, stored.ClaimedBy));
        }

        Assert.Equal(WebInterfaceProgressState.Connecting, (await Service.GetWebInterfaceProgressAsync(technician, start.Value.ClaimId))!.State);

        // A link opens one session only.
        var again = await Service.ClaimWebInterfaceAsync(claim, RandomNumberGenerator.GetBytes(32), Connect, "windows/amd64", "203.0.113.9");
        Assert.Equal(RemoteSessionService.ClaimProblem, again.Problem);
    }

    [Fact]
    public async Task A_wrong_secret_a_late_claim_and_an_old_fleeto_connect_are_refused()
    {
        var (endpoint, technician) = await ProxmoxAsync();
        var start = (await Service.StartWebInterfaceAsync(technician, endpoint.Id, RemoteSessionKind.ProxmoxWeb, null)).Value!;
        var claim = ClaimOf(start.Link);
        var key = RandomNumberGenerator.GetBytes(32);

        var wrong = claim[..^4] + (claim.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA");
        Assert.Equal(RemoteSessionService.ClaimProblem, (await Service.ClaimWebInterfaceAsync(wrong, key, Connect, "linux/amd64", null)).Problem);
        Assert.Equal(RemoteSessionService.ClaimProblem, (await Service.ClaimWebInterfaceAsync("not-a-claim", key, Connect, "linux/amd64", null)).Problem);

        // Too old a Fleeto Connect: refused with the way out, and the link still works for the current one.
        foreach (var version in new[] { "0.8.0-alpha.5", "0.9.0" })
        {
            var old = await Service.ClaimWebInterfaceAsync(claim, key, version, "linux/amd64", null);
            Assert.Contains("too old", old.Problem);
            Assert.Contains("Download the current one", old.Problem);
        }

        Assert.Contains("invalid session key", (await Service.ClaimWebInterfaceAsync(claim, new byte[32], Connect, "linux/amd64", null)).Problem);

        _fixture.Database.Time.Advance(RemoteSessionRules.ClaimValidity + TimeSpan.FromSeconds(1));
        Assert.Equal(RemoteSessionService.ClaimProblem, (await Service.ClaimWebInterfaceAsync(claim, key, Connect, "linux/amd64", null)).Problem);
        Assert.Equal(WebInterfaceProgressState.NotClaimed, (await Service.GetWebInterfaceProgressAsync(technician, start.ClaimId))!.State);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.False(await db.RemoteSessionParticipants.AnyAsync(p => p.Id == start.ClaimId));
    }

    [Fact]
    public async Task Only_a_managed_proxmox_host_with_a_current_agent_and_the_permission()
    {
        var (debian, technician) = await ProxmoxAsync(osName: "Debian GNU/Linux 12 (bookworm)");
        Assert.Contains("Proxmox VE host", (await Service.StartWebInterfaceAsync(technician, debian.Id, RemoteSessionKind.ProxmoxWeb, null)).Problem);

        var (old, oldTechnician) = await ProxmoxAsync(agentVersion: "0.8.0-alpha.5");
        Assert.Contains("needs Fleeto " + RemoteSessionRules.MinimumProxmoxAgentVersion, (await Service.StartWebInterfaceAsync(oldTechnician, old.Id, RemoteSessionKind.ProxmoxWeb, null)).Problem);

        var (proxmox, _) = await ProxmoxAsync();
        var readOnly = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Service.StartWebInterfaceAsync(readOnly, proxmox.Id, RemoteSessionKind.ProxmoxWeb, null)).Problem);
        Assert.Null(await Service.GetWebInterfaceTargetAsync(readOnly, proxmox.Id, RemoteSessionKind.ProxmoxWeb));

        // A user whose groups do not give the client does not see the endpoint.
        var elsewhere = WebFixtureBase.CallerWith(new RestrictedClientScope([Guid.NewGuid()]), FleetoRoles.Technician);
        Assert.Null(await Service.GetWebInterfaceTargetAsync(elsewhere, proxmox.Id, RemoteSessionKind.ProxmoxWeb));
    }

    [Fact]
    public async Task Ending_in_fleeto_stops_the_link_and_revokes_the_connection()
    {
        var (endpoint, technician) = await ProxmoxAsync();
        var unclaimed = (await Service.StartWebInterfaceAsync(technician, endpoint.Id, RemoteSessionKind.ProxmoxWeb, null)).Value!;
        await Service.EndWebInterfaceAsync(technician, unclaimed.ClaimId);
        Assert.Equal(RemoteSessionService.ClaimProblem,
            (await Service.ClaimWebInterfaceAsync(ClaimOf(unclaimed.Link), RandomNumberGenerator.GetBytes(32), Connect, "linux/amd64", null)).Problem);

        var start = (await Service.StartWebInterfaceAsync(technician, endpoint.Id, RemoteSessionKind.ProxmoxWeb, null)).Value!;
        var signer = SignAsync(start.ClaimId);
        Assert.True((await Service.ClaimWebInterfaceAsync(ClaimOf(start.Link), RandomNumberGenerator.GetBytes(32), Connect, "linux/amd64", null)
            .WaitAsync(ClaimPatience)).Success);
        await signer;

        // Somebody else cannot end it.
        await Service.EndWebInterfaceAsync(WebFixtureBase.Technician(), start.ClaimId);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            Assert.Null((await db.RemoteSessionParticipants.AsNoTracking().SingleAsync(p => p.Id == start.ClaimId)).RevokedAt);
        }

        Assert.DoesNotContain(start.ClaimId.ToString(), _fixture.Database.Bus.PayloadsFor(NotificationChannels.RemoteParticipantEnded));

        await Service.EndWebInterfaceAsync(technician, start.ClaimId);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            Assert.NotNull((await db.RemoteSessionParticipants.AsNoTracking().SingleAsync(p => p.Id == start.ClaimId)).RevokedAt);
        }

        // The gateway hears it at once; the other open pages of the user do not reload, because its rights did not change.
        Assert.Single(_fixture.Database.Bus.PayloadsFor(NotificationChannels.RemoteParticipantEnded), start.ClaimId.ToString());
        Assert.Equal(0, ConnectedParticipants.AccessNotifications(_fixture.Database, technician.UserId));
    }

    [Theory]
    [InlineData("Endpoints")]
    [InlineData("RemoteSessions")]
    public async Task Ending_while_fleeto_connect_takes_the_link_opens_nothing_that_stays(string heldTable)
    {
        // The claim is taken and stops at a table the test holds: before the session is written (Endpoints), or while it is (RemoteSessions).
        var (endpoint, technician) = await ProxmoxAsync();
        var start = (await Service.StartWebInterfaceAsync(technician, endpoint.Id, RemoteSessionKind.ProxmoxWeb, null)).Value!;
        await using var holder = _fixture.Database.DbFactory.CreateSystem();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlRawAsync(heldTable == "Endpoints"
            ? """LOCK TABLE "Endpoints" IN ACCESS EXCLUSIVE MODE"""
            : """LOCK TABLE "RemoteSessions" IN ACCESS EXCLUSIVE MODE""");
        using var patience = new CancellationTokenSource(SignerPatience);
        var claim = Service.ClaimWebInterfaceAsync(ClaimOf(start.Link), RandomNumberGenerator.GetBytes(32), Connect, "linux/amd64", null, patience.Token);
        await using var read = _fixture.Database.DbFactory.CreateSystem();
        while (!await read.RemoteSessionClaims.AsNoTracking().AnyAsync(c => c.Id == start.ClaimId && c.ClaimedAt != null, patience.Token))
        {
            await Task.Delay(10, patience.Token);
        }

        while (await read.Database.SqlQueryRaw<int>(
                   """SELECT count(*)::int AS "Value" FROM pg_locks WHERE NOT granted AND relation = to_regclass({0})""", $"\"{heldTable}\"")
                   .SingleAsync(patience.Token) == 0)
        {
            await Task.Delay(10, patience.Token);
        }

        var end = Service.EndWebInterfaceAsync(technician, start.ClaimId, patience.Token);
        await Task.WhenAny(end, Task.Delay(300));
        await transaction.CommitAsync();
        await end;

        if (heldTable == "Endpoints")
        {
            Assert.Equal(RemoteSessionService.EndedBeforeStartProblem, (await claim).Problem);
            Assert.False(await read.RemoteSessionParticipants.AnyAsync(p => p.Id == start.ClaimId));
            Assert.Equal(WebInterfaceProgressState.Failed, (await Service.GetWebInterfaceProgressAsync(technician, start.ClaimId))!.State);
            return;
        }

        Assert.NotNull((await read.RemoteSessionParticipants.AsNoTracking().SingleAsync(p => p.Id == start.ClaimId)).RevokedAt);
        patience.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => claim);
    }

    [Fact]
    public async Task A_new_password_also_ends_a_link_that_was_not_used_yet()
    {
        var (endpoint, technician) = await ProxmoxAsync();
        var start = (await Service.StartWebInterfaceAsync(technician, endpoint.Id, RemoteSessionKind.ProxmoxWeb, null)).Value!;
        var changed = await _fixture.Services.GetRequiredService<UserAdminService>().SetPasswordAsync(WebFixtureBase.Admin(), technician.UserId,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aA1");
        Assert.True(changed.Success, changed.Problem);

        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var claimed = await Service.ClaimWebInterfaceAsync(ClaimOf(start.Link), RandomNumberGenerator.GetBytes(32), Connect, "linux/amd64", null, patience.Token);
        Assert.Equal(RemoteSessionService.ClaimProblem, claimed.Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.False(await db.RemoteSessionParticipants.AnyAsync(p => p.Id == start.ClaimId));
    }

    [Fact]
    public async Task A_link_that_is_being_used_while_the_sessions_of_its_user_end_opens_nothing_that_stays()
    {
        // The end of the sessions falls in between the claim and the session it becomes, before and after the change is committed.
        for (var round = 0; round < 8; round++)
        {
            var (endpoint, technician) = await ProxmoxAsync();
            var start = (await Service.StartWebInterfaceAsync(technician, endpoint.Id, RemoteSessionKind.ProxmoxWeb, null)).Value!;
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            await using var transaction = await db.Database.BeginTransactionAsync();
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var claim = Service.ClaimWebInterfaceAsync(ClaimOf(start.Link), RandomNumberGenerator.GetBytes(32), Connect, "linux/amd64", null, patience.Token);
            await Task.Delay(round * 5);
            await AccessChanges.RevokeAllAsync(db, [technician.UserId], _fixture.Database.Time.GetUtcNow().UtcDateTime, CancellationToken.None);
            await Task.Delay(30);
            await transaction.CommitAsync();

            await using var read = _fixture.Database.DbFactory.CreateSystem();
            var waiting = Stopwatch.StartNew();
            RemoteSessionParticipant? participant = null;
            while (!claim.IsCompleted && participant is null && waiting.Elapsed < SignerPatience)
            {
                participant = await read.RemoteSessionParticipants.AsNoTracking().SingleOrDefaultAsync(p => p.Id == start.ClaimId);
                await Task.Delay(10);
            }

            participant ??= await read.RemoteSessionParticipants.AsNoTracking().SingleOrDefaultAsync(p => p.Id == start.ClaimId);
            Assert.True(participant is null || participant.RevokedAt is not null, $"Round {round}: a connection outlived the end of the sessions.");
            patience.Cancel();
            try
            {
                Assert.False((await claim).Success);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public async Task The_synology_web_interface_is_its_own_kind_with_its_own_permission()
    {
        // The same claim of Fleeto Connect, for a Synology NAS: the session it becomes is of the Synology web interface.
        var (nas, technician) = await ProxmoxAsync(osName: "Synology DSM 7.1.1-42962 Update 8", agentVersion: RemoteSessionRules.MinimumSynologyAgentVersion);
        var start = await Service.StartWebInterfaceAsync(technician, nas.Id, RemoteSessionKind.SynologyWeb, null);
        Assert.True(start.Success, start.Problem);
        var target = await Service.GetWebInterfaceTargetAsync(technician, nas.Id, RemoteSessionKind.SynologyWeb);
        Assert.Equal(("Synology web interface", "DSM"), (target!.Name, target.Product));

        // A Fleeto Connect that knows only the Proxmox web interface is refused with the way out.
        var claim = ClaimOf(start.Value!.Link);
        Assert.Contains("too old for the Synology web interface",
            (await Service.ClaimWebInterfaceAsync(claim, RandomNumberGenerator.GetBytes(32), "0.8.0-alpha.6", "windows/amd64", null)).Problem);

        var signer = SignAsync(start.Value.ClaimId);
        var ticket = await Service.ClaimWebInterfaceAsync(claim, RandomNumberGenerator.GetBytes(32), Connect,
            "windows/amd64", null).WaitAsync(ClaimPatience);
        await signer;
        Assert.True(ticket.Success, ticket.Problem);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var participant = await db.RemoteSessionParticipants.AsNoTracking().SingleAsync(p => p.Id == start.Value.ClaimId);
            var session = await db.RemoteSessions.AsNoTracking().SingleAsync(s => s.Id == participant.SessionId);
            Assert.Equal((RemoteSessionKind.SynologyWeb, AgentComponent.Agent), (session.Kind, session.Component));
            Assert.Equal(RemoteSessionKind.SynologyWeb, (await db.RemoteSessionClaims.AsNoTracking().SingleAsync(c => c.Id == start.Value.ClaimId)).Kind);
        }

        // The kind and the endpoint must match: no Proxmox web interface on a NAS, no Synology web interface on a Proxmox VE host.
        Assert.Contains("Proxmox VE host", (await Service.StartWebInterfaceAsync(technician, nas.Id, RemoteSessionKind.ProxmoxWeb, null)).Problem);
        var (proxmox, proxmoxTechnician) = await ProxmoxAsync(agentVersion: RemoteSessionRules.MinimumSynologyAgentVersion);
        Assert.Contains("Synology NAS", (await Service.StartWebInterfaceAsync(proxmoxTechnician, proxmox.Id, RemoteSessionKind.SynologyWeb, null)).Problem);

        // An agent older than the Synology web interface is told to update.
        var (old, oldTechnician) = await ProxmoxAsync(osName: "Synology DSM 7.2-64570", agentVersion: "0.8.0-alpha.8");
        Assert.Contains("needs Fleeto " + RemoteSessionRules.MinimumSynologyAgentVersion,
            (await Service.StartWebInterfaceAsync(oldTechnician, old.Id, RemoteSessionKind.SynologyWeb, null)).Problem);

        // The permission of one web interface does not open the other, and a kind that is no web interface opens nothing.
        var proxmoxOnly = new Caller(technician.UserId, "Tess Tech", "tess@example.com", ["custom"], SystemClientScope.Instance,
            Granted: new HashSet<string>([Permissions.ClientsView, Permissions.RemoteProxmox]));
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Service.StartWebInterfaceAsync(proxmoxOnly, nas.Id, RemoteSessionKind.SynologyWeb, null)).Problem);
        Assert.Null(await Service.GetWebInterfaceTargetAsync(proxmoxOnly, nas.Id, RemoteSessionKind.SynologyWeb));
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Service.StartWebInterfaceAsync(technician, nas.Id, RemoteSessionKind.RemoteBackground, null)).Problem);
    }

    [Fact]
    public void An_older_fleeto_connect_is_refused_but_never_the_one_the_instance_hands_out()
    {
        Assert.False(RemoteSessionRules.ConnectVersionAccepted("0.9.0", "0.9.1"));
        Assert.True(RemoteSessionRules.ConnectVersionAccepted("0.9.1", "0.9.1"));
        Assert.True(RemoteSessionRules.ConnectVersionAccepted("0.10.0", "0.9.1"));
        // A test build of the version that raised the minimum counts as older than it.
        Assert.True(RemoteSessionRules.ConnectVersionAccepted("0.9.1-alpha.1", "0.9.1-alpha.1"));
        Assert.False(RemoteSessionRules.ConnectVersionAccepted("0.9.1-alpha.1", "0.9.1"));
        Assert.False(RemoteSessionRules.ConnectVersionAccepted("0.0.0-dev", "0.9.1"));
        Assert.False(RemoteSessionRules.ConnectVersionAccepted(null, "0.9.1"));
    }

    [Fact]
    public void The_download_names_a_place_outside_the_instance_to_compare_its_sha_256()
    {
        Assert.Equal("https://github.com/404-developer-AI/Fleeto/releases/tag/v0.9.1", ConnectDownloads.ReleasePage("0.9.1"));
        Assert.Null(ConnectDownloads.ReleasePage("0.0.0-dev"));
        Assert.Equal(@"(Get-FileHash .\fleeto-connect.exe).Hash.ToLower()", ConnectDownloads.Find("windows")!.HashCommandOf("0.9.1"));
        Assert.Equal("sha256sum fleeto-connect_0.9.1_amd64.deb", ConnectDownloads.Find("ubuntu")!.HashCommandOf("0.9.1"));
    }

    [Fact]
    public void The_link_names_the_host_of_the_instance()
    {
        var id = Guid.Parse("1c2d3e4f-5a6b-4c7d-8e9f-0a1b2c3d4e5f");
        Assert.Equal($"fleeto-connect://open?instance=rmm.customer.example&claim={id:D}.secret",
            RemoteSessionService.ConnectLink("https://rmm.customer.example/", id, "secret"));
        Assert.Equal($"fleeto-connect://open?instance=localhost%3A7100&claim={id:D}.secret",
            RemoteSessionService.ConnectLink("https://localhost:7100", id, "secret"));
    }
}
