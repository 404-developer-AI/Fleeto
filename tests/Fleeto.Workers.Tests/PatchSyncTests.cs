using System.Net;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Guarantees of the patch sync (0.4.0 step 2): state is stored for the endpoint it belongs to and for no other, only
/// managed endpoints get it, detail is read for endpoints that miss something, an endpoint the product does not patch or
/// has not seen opens an alert, maintenance keeps quiet, and an endpoint the product forgets loses its state.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class PatchSyncTests
{
    private const string Tenant = "org-patch";
    private readonly WorkersFixture _fixture;

    public PatchSyncTests(WorkersFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(Client Client, Integration Integration)> SeedAsync(string code)
    {
        // Patching is a managed feature, so the instance needs a license that allows the managed tier.
        await _fixture.Db.LoadTestLicenseAsync(1000);
        var client = await _fixture.Db.CreateClientAsync(code);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.Integrations.RemoveRange(await db.Integrations.ToListAsync());
        await db.SaveChangesAsync();

        var integration = new Integration
        {
            Id = Guid.NewGuid(),
            Type = IntegrationType.Action1,
            Region = Action1Region.Europe,
            CredentialName = "api-key-patch@action1.com",
            Enabled = true,
            CreatedAt = _fixture.Now,
            UpdatedAt = _fixture.Now
        };
        integration.EncryptedCredentials = IntegrationCredentials.Protect(_fixture.Db.SecretProtector, integration.Id,
            new Action1Credentials(integration.CredentialName, "patch-secret"));
        db.Integrations.Add(integration);
        db.IntegrationMappings.Add(new IntegrationMapping
        {
            Id = Guid.NewGuid(),
            IntegrationId = integration.Id,
            ClientId = client.Id,
            ExternalTenantId = Tenant,
            ExternalTenantName = "Patch org",
            CreatedAt = _fixture.Now
        });
        await db.SaveChangesAsync();
        return (client, integration);
    }

    /// <summary>An endpoint with an inventory that reports the Action1 agent id.</summary>
    private async Task<Endpoint> CreateEndpointAsync(Client client, string action1Id, EndpointTier tier = EndpointTier.Managed,
        string hostname = "PATCH-01", DateTime? receivedAt = null)
    {
        var site = await _fixture.Db.CreateSiteAsync(client.Id, "Site " + Guid.NewGuid().ToString("N")[..6]);
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, tier, hostname);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.InventorySnapshots.Add(new InventorySnapshot
        {
            EndpointId = endpoint.Id,
            ClientId = client.Id,
            ReceivedAt = receivedAt ?? _fixture.Now,
            Hash = Guid.NewGuid().ToString("N"),
            Action1AgentId = action1Id
        });
        await db.SaveChangesAsync();
        return endpoint;
    }

    private PatchSyncService Service(StubHandler handler) =>
        new(_fixture.Db.DbFactory, _fixture.Db.Bus,
            new Action1ClientFactory(_fixture.Db.SecretProtector, _fixture.Db.Time, NullLoggerFactory.Instance,
                IntegrationBudgets.WorkerRequestsPerMinute, () => handler),
            new AlertNotificationService(_fixture.Db.Time), _fixture.Db.Licenses, _fixture.Heartbeat(), _fixture.Db.Time,
            NullLogger<PatchSyncService>.Instance);

    [Fact]
    public async Task The_counts_of_an_endpoint_are_stored_and_its_missing_updates_are_read()
    {
        var (client, _) = await SeedAsync("PS1" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 2, other: 3)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var state = await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.EndpointId == endpoint.Id);
        Assert.Equal(2, state.MissingCritical);
        Assert.Equal(3, state.MissingOther);
        Assert.False(state.IsCompliant);
        Assert.Equal(Tenant, state.ExternalTenantId);
        Assert.Equal(PatchCoverage.Active, state.Coverage);

        var updates = await db.EndpointMissingUpdates.AsNoTracking().Where(u => u.EndpointId == endpoint.Id).ToListAsync();
        Assert.Equal(2, updates.Count);
        var windows = Assert.Single(updates, u => u.KbNumber == "KB5034123");
        Assert.Equal((PatchSeverity.Critical, "10.0.20348.2700", "Security Updates", "New", new DateOnly(2026, 9, 9)),
            (windows.Severity, windows.Version, windows.UpdateType, windows.ApprovalStatus, windows.ReleaseDate));
        Assert.Equal(["CVE-2026-1001", "CVE-2026-1002"], windows.Cves);
        var chrome = Assert.Single(updates, u => u.Name == "Google Chrome");
        Assert.Equal((PatchSeverity.Important, "125.0.1", "Approved"), (chrome.Severity, chrome.InstalledVersion, chrome.ApprovalStatus));
        Assert.Empty(chrome.Cves);
    }

    [Fact]
    public async Task A_sync_that_was_done_while_the_clock_ran_ahead_does_not_hold_back_the_next_one()
    {
        var (client, _) = await SeedAsync("PSF" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 0)] };

        await SyncedAsync(_fixture.Now);
        Assert.Equal(0, await StatesAsync());
        await SyncedAsync(_fixture.Now.AddDays(100));
        Assert.Equal(1, await StatesAsync());

        async Task SyncedAsync(DateTime at)
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.PatchSyncedAt, at));
        }

        async Task<int> StatesAsync()
        {
            await Service(handler).SyncAsync(force: false, CancellationToken.None);
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            return await db.EndpointPatchStates.CountAsync(p => p.EndpointId == endpoint.Id);
        }
    }

    [Fact]
    public async Task An_endpoint_that_misses_nothing_keeps_no_update_rows_and_costs_no_extra_call()
    {
        var (client, _) = await SeedAsync("PS2" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 0, other: 0)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        Assert.Equal(0, handler.DetailCalls);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.True((await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.EndpointId == endpoint.Id)).IsCompliant);
        Assert.Empty(await db.EndpointMissingUpdates.AsNoTracking().Where(u => u.EndpointId == endpoint.Id).ToListAsync());
    }

    [Fact]
    public async Task Patch_state_never_lands_on_an_endpoint_of_another_client()
    {
        var (client, _) = await SeedAsync("PS3" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        // Another client whose endpoint reports the same Action1 id: only the mapped client may receive the state.
        var other = await _fixture.Db.CreateClientAsync("OTH" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var strangerEndpoint = await CreateEndpointAsync(other, action1Id, hostname: "STRANGER");
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 0)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Empty(await db.EndpointPatchStates.AsNoTracking().Where(p => p.EndpointId == strangerEndpoint.Id).ToListAsync());
        Assert.Empty(await db.EndpointPatchStates.AsNoTracking().Where(p => p.ClientId == other.Id).ToListAsync());
        Assert.Empty(await db.EndpointPatchStates.AsNoTracking().Where(p => p.ClientId == client.Id).ToListAsync());
    }

    [Fact]
    public async Task Two_endpoints_of_one_client_reporting_one_Action1_id_do_not_stop_the_sync_and_the_newest_reporter_gets_the_state()
    {
        var (client, _) = await SeedAsync("PSD" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var cloned = Guid.NewGuid().ToString();
        var older = await CreateEndpointAsync(client, cloned, hostname: "CLONE-OLD", receivedAt: _fixture.Now.AddHours(-2));
        var newer = await CreateEndpointAsync(client, cloned.ToUpperInvariant(), hostname: "CLONE-NEW");
        // Another endpoint of the same organization must still be synced in the same pass.
        var bystanderId = Guid.NewGuid().ToString();
        var bystander = await CreateEndpointAsync(client, bystanderId, hostname: "BYSTANDER");
        var handler = new StubHandler { Endpoints = [Reported(cloned, critical: 1, other: 0), Reported(bystanderId, critical: 0, other: 0)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(1, (await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.EndpointId == newer.Id)).MissingCritical);
        Assert.Empty(await db.EndpointPatchStates.AsNoTracking().Where(p => p.EndpointId == older.Id).ToListAsync());
        Assert.True((await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.EndpointId == bystander.Id)).IsCompliant);
    }

    private async Task OnlineAsync(Endpoint endpoint, bool online)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsOnline, online));
    }

    [Fact]
    public async Task An_endpoint_keeps_its_patch_state_while_it_is_online_and_another_endpoint_reports_its_Action1_agent()
    {
        var (client, _) = await SeedAsync("PSH" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var holder = await CreateEndpointAsync(client, action1Id, hostname: "HOLDER", receivedAt: _fixture.Now.AddHours(-2));
        await OnlineAsync(holder, true);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 0)] };
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        // Another endpoint of the client reports the same agent, and later than the one that has the state.
        var claimant = await CreateEndpointAsync(client, action1Id.ToUpperInvariant(), hostname: "CLAIMANT");
        await OnlineAsync(claimant, true);
        await Service(handler).SyncAsync(force: true, CancellationToken.None);
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(holder.Id, (await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.ClientId == client.Id)).EndpointId);
            Assert.True(await db.EndpointMissingUpdates.AnyAsync(u => u.EndpointId == holder.Id));
            var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.ClientId == client.Id && a.Kind == AlertKind.PatchState);
            Assert.Equal((claimant.Id, "claim", AlertState.Open), (alert.EndpointId, alert.Target, alert.State));
            Assert.Contains("CLAIMANT", alert.Title);
            Assert.Contains("HOLDER", alert.Title);
        }

        // Once the holder is offline, as after enrolling a machine again, the other one takes over and the alert resolves.
        await OnlineAsync(holder, false);
        await Service(handler).SyncAsync(force: true, CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(claimant.Id, (await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.ClientId == client.Id)).EndpointId);
            Assert.Equal(AlertState.Resolved, (await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == claimant.Id && a.Target == "claim")).State);
        }

        // Back online, the first one does not take it back by itself: it gets the alert now.
        await OnlineAsync(holder, true);
        await Service(handler).SyncAsync(force: true, CancellationToken.None);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(claimant.Id, (await read.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.ClientId == client.Id)).EndpointId);
        Assert.Equal(holder.Id, (await read.Alerts.AsNoTracking()
            .SingleAsync(a => a.ClientId == client.Id && a.Target == "claim" && a.State != AlertState.Resolved)).EndpointId);
    }

    [Fact]
    public async Task An_offline_endpoint_keeps_its_patch_state_while_no_other_endpoint_that_reports_its_agent_is_online()
    {
        var (client, _) = await SeedAsync("PSO" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var holder = await CreateEndpointAsync(client, action1Id, hostname: "HOLDER", receivedAt: _fixture.Now.AddHours(-2));
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 0)] };
        await Service(handler).SyncAsync(force: true, CancellationToken.None);
        await CreateEndpointAsync(client, action1Id, hostname: "OTHER");
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(holder.Id, (await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.ClientId == client.Id)).EndpointId);
        Assert.False(await db.Alerts.AnyAsync(a => a.ClientId == client.Id && a.Target == "claim"));
    }

    [Fact]
    public async Task An_agent_only_endpoint_gets_no_patch_state()
    {
        var (client, _) = await SeedAsync("PS4" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id, EndpointTier.AgentOnly);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 5, other: 0)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Empty(await db.EndpointPatchStates.AsNoTracking().Where(p => p.EndpointId == endpoint.Id).ToListAsync());
    }

    [Fact]
    public async Task An_endpoint_the_product_no_longer_patches_opens_an_alert_that_resolves_when_it_does_again()
    {
        var (client, _) = await SeedAsync("PS5" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id, hostname: "INACTIVE-01");
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 0, other: 0, active: false)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var alert = await db.Alerts.AsNoTracking()
                .SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState);
            Assert.Equal(AlertState.Open, alert.State);
            Assert.Equal("coverage", alert.Target);
            Assert.Contains("not patched by Action1", alert.Title);
            Assert.Contains("INACTIVE-01", alert.Title);
        }

        handler.Endpoints = [Reported(action1Id, critical: 0, other: 0)];
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        var resolved = await read.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState);
        Assert.Equal(AlertState.Resolved, resolved.State);
        Assert.Equal("Action1 patches this endpoint again.", resolved.ResolvedReason);
    }

    [Fact]
    public async Task A_state_the_product_has_not_refreshed_for_a_week_opens_an_alert()
    {
        var (client, _) = await SeedAsync("PS6" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id, hostname: "STALE-01");
        var handler = new StubHandler
        {
            Endpoints = [Reported(action1Id, critical: 0, other: 0, lastSeen: _fixture.Now - TimeSpan.FromDays(9))]
        };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState);
        Assert.Equal("stale", alert.Target);
        Assert.Contains("has not seen STALE-01", alert.Title);
    }

    [Fact]
    public async Task An_endpoint_in_maintenance_gets_its_state_but_no_alert()
    {
        var (client, _) = await SeedAsync("PS7" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id, hostname: "QUIET-01");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var tracked = await db.Endpoints.SingleAsync(e => e.Id == endpoint.Id);
            tracked.MaintenanceStartedAt = _fixture.Now - TimeSpan.FromHours(1);
            tracked.MaintenanceEndsAt = _fixture.Now + TimeSpan.FromHours(1);
            await db.SaveChangesAsync();
        }

        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 0, active: false)] };
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.NotNull(await read.EndpointPatchStates.AsNoTracking().SingleOrDefaultAsync(p => p.EndpointId == endpoint.Id));
        Assert.Empty(await read.Alerts.AsNoTracking().Where(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState).ToListAsync());
    }

    [Fact]
    public async Task Nothing_is_read_and_open_alerts_are_resolved_when_the_license_no_longer_allows_the_managed_tier()
    {
        var (client, _) = await SeedAsync("PS9" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id, hostname: "EXPIRED-01");
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 0, other: 0, active: false)] };
        await Service(handler).SyncAsync(force: true, CancellationToken.None);
        await using (var check = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(AlertState.Open,
                (await check.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState)).State);
        }

        // Past the grace period every endpoint behaves as agent-only.
        await _fixture.Db.LoadTestLicenseAsync(1000, expiresAt: _fixture.Now.AddDays(-20));
        var second = new StubHandler { Endpoints = [Reported(action1Id, critical: 9, other: 9)] };
        await Service(second).SyncAsync(force: true, CancellationToken.None);

        Assert.Equal(0, second.DetailCalls);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState);
        Assert.Equal(AlertState.Resolved, alert.State);
        var state = await db.EndpointPatchStates.AsNoTracking().SingleAsync(p => p.EndpointId == endpoint.Id);
        Assert.Equal(0, state.MissingCritical);
    }

    [Fact]
    public async Task An_endpoint_the_product_forgets_loses_its_state_instead_of_keeping_an_old_one()
    {
        var (client, _) = await SeedAsync("PS8" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 1)] };
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        handler.Endpoints = [];
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Empty(await db.EndpointPatchStates.AsNoTracking().Where(p => p.EndpointId == endpoint.Id).ToListAsync());
        Assert.Empty(await db.EndpointMissingUpdates.AsNoTracking().Where(u => u.EndpointId == endpoint.Id).ToListAsync());
    }

    [Fact]
    public async Task A_missing_updates_check_gets_its_result_from_the_sync_opens_an_alert_and_resolves_when_Action1_forgets_the_endpoint()
    {
        var (client, _) = await SeedAsync("PMU" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id);
        var check = await _fixture.CreateCheckAsync(new Site { Id = endpoint.SiteId, ClientId = client.Id }, CheckType.MissingUpdates,
            warning: 1, critical: 10_000, name: "Old updates", parameters: """{"severity":"critical"}""");
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 1)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        // Only the critical update counts; it was released on 2026-09-09 in the stub.
        var days = DateOnly.FromDateTime(_fixture.Now).DayNumber - new DateOnly(2026, 9, 9).DayNumber;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var result = await db.CheckResults.AsNoTracking().SingleAsync(r => r.EndpointId == endpoint.Id && r.CheckDefinitionId == check.Id);
            Assert.Equal(days, result.Value);
            Assert.Contains("KB5034123", result.Detail);
            Assert.DoesNotContain("Google Chrome", result.Detail);
        }

        await _fixture.CheckEvaluation().EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.CheckDefinitionId == check.Id);
            Assert.Equal((AlertKind.Check, AlertState.Open, AlertSeverity.Warning), (alert.Kind, alert.State, alert.Severity));
        }

        handler.Endpoints = [];
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.CheckDefinitionId == check.Id);
            Assert.Equal((AlertState.Resolved, MissingUpdateChecks.ResolvedReasonGone), (alert.State, alert.ResolvedReason));
            Assert.False(await db.CheckStates.AnyAsync(s => s.EndpointId == endpoint.Id && s.CheckDefinitionId == check.Id));
        }
    }

    [Fact]
    public async Task An_endpoint_that_misses_something_not_yet_read_in_detail_gets_no_missing_updates_result()
    {
        var (client, _) = await SeedAsync("PMV" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id);
        var check = await _fixture.CreateCheckAsync(new Site { Id = endpoint.SiteId, ClientId = client.Id }, CheckType.MissingUpdates,
            warning: 14, critical: 30);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 1, other: 0)], FailDetail = true };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        // Fleeto knows only that something is missing, not how old it is: no result, never a made-up 0.
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.False(await db.CheckResults.AnyAsync(r => r.EndpointId == endpoint.Id && r.CheckDefinitionId == check.Id));
    }

    [Fact]
    public async Task A_compliant_endpoint_gets_a_missing_updates_result_of_zero()
    {
        var (client, _) = await SeedAsync("PMW" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var action1Id = Guid.NewGuid().ToString();
        var endpoint = await CreateEndpointAsync(client, action1Id);
        var check = await _fixture.CreateCheckAsync(new Site { Id = endpoint.SiteId, ClientId = client.Id }, CheckType.MissingUpdates,
            warning: 14, critical: 30);
        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 0, other: 0)] };

        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var result = await db.CheckResults.AsNoTracking().SingleAsync(r => r.EndpointId == endpoint.Id && r.CheckDefinitionId == check.Id);
        Assert.Equal(0, result.Value);
    }

    private ReportedEndpoint Reported(string id, int critical, int other, bool active = true, DateTime? lastSeen = null) =>
        new(id, critical, other, active, lastSeen ?? _fixture.Now - TimeSpan.FromMinutes(5));

    private sealed record ReportedEndpoint(string Id, int Critical, int Other, bool Active, DateTime LastSeen);

    /// <summary>Answers like Action1 does for the endpoint listing and the missing updates of one endpoint.</summary>
    [Fact]
    public async Task An_endpoint_enrolled_again_under_another_client_is_queued_to_move_to_that_organization_while_Action1_follows_clients()
    {
        var (oldClient, integration) = await SeedAsync("PSM" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var newClient = await _fixture.Db.CreateClientAsync();
        var action1Id = Guid.NewGuid().ToString();
        var stale = await CreateEndpointAsync(oldClient, action1Id, hostname: "MOVED-OLD");
        await CreateEndpointAsync(newClient, action1Id.ToUpperInvariant(), hostname: "MOVED-NEW");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // The record left under the old client reported last a day ago; the new one reports now.
            (await db.InventorySnapshots.SingleAsync(i => i.EndpointId == stale.Id)).ReceivedAt = _fixture.Now.AddDays(-1);
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = newClient.Id, ExternalTenantId = "org-new",
                ExternalTenantName = "New org", CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        var handler = new StubHandler { Endpoints = [Reported(action1Id, critical: 0, other: 0)], ListedIn = Tenant };

        // Not while Action1 does not follow the clients.
        await Service(handler).SyncAsync(force: true, CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.False(await db.IntegrationOperations.AnyAsync(o => o.IntegrationId == integration.Id));
            (await db.Integrations.SingleAsync(i => i.Id == integration.Id)).FollowClients = true;
            await db.SaveChangesAsync();
        }

        // Twice: a move that already waits is not queued again.
        await Service(handler).SyncAsync(force: true, CancellationToken.None);
        await Service(handler).SyncAsync(force: true, CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        var move = await read.IntegrationOperations.AsNoTracking().SingleAsync(o => o.IntegrationId == integration.Id);
        Assert.Equal(IntegrationOperationKind.MoveEndpoint, move.Kind);
        Assert.Equal(newClient.Id, move.TargetClientId);
        Assert.Equal(Tenant, move.ExternalTenantId);
        Assert.Equal(action1Id, move.ExternalEndpointId);
        Assert.Equal("MOVED-NEW", move.Name);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public IReadOnlyList<ReportedEndpoint> Endpoints { get; set; } = [];
        public int DetailCalls { get; private set; }

        /// <summary>True answers the missing updates of an endpoint with an error, as a failing Action1 would.</summary>
        public bool FailDetail { get; init; }

        /// <summary>The one organization that reports <see cref="Endpoints"/>; null has every organization report them.</summary>
        public string? ListedIn { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth2/token", StringComparison.Ordinal))
            {
                return Task.FromResult(Json("""{"access_token":"token","expires_in":3600,"token_type":"Bearer"}"""));
            }

            if (path.EndsWith("/missing-updates", StringComparison.Ordinal))
            {
                DetailCalls++;
                if (FailDetail)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"user_message":"Bad request"}""", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(Json("""
                    {"items":[
                      {"id":"upd-1","name":"2026-09 Cumulative Update","vendor":"Microsoft","kb_number":"KB5034123",
                       "reboot_needed":"Possibly","update_type":"Windows",
                       "versions":[{"version":"10.0.20348.2700","security_severity":"Critical","update_type":"Security Updates",
                         "release_date":"2026-09-09","approval_status":"New","security_CVE":"CVE-2026-1001, CVE-2026-1002"}]},
                      {"id":"upd-2","name":"Google Chrome","vendor":"Google","reboot_needed":"Unknown","update_type":"App",
                       "versions":[{"version":"126.0.6478.115","security_severity":"Important","version_outdated":"125.0.1",
                         "approval_status":"Approved"}]}
                    ],"total_items":2}
                    """));
            }

            var listed = ListedIn is null || path.Contains($"/{ListedIn}", StringComparison.Ordinal) ? Endpoints : [];
            var items = listed.Select(e => $$$"""
                {"id":"{{{e.Id}}}","organization_id":"{{{Tenant}}}","name":"reported","device_name":"reported",
                 "platform":"Windows","agent_version":"2.0.33","last_seen":"{{{e.LastSeen:yyyy-MM-dd_HH-mm-ss}}}",
                 "subscription_status":"{{{(e.Active ? "Active" : "Inactive")}}}","reboot_required":false,
                 "missing_updates":{"critical":{{{e.Critical}}},"other":{{{e.Other}}}}}
                """);
            return Task.FromResult(Json($$"""{"items":[{{string.Join(",", items)}}],"total_items":{{listed.Count}}}"""));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
