using System.Net;
using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Health;
using Fleeto.Workers.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// The patch state of Action1 says only what is known (after 0.9.1): what Action1 leaves out is unknown and never good, a state nobody reads any
/// more goes, one organization, endpoint or request that fails never holds up the others, and an Action1 agent is removed only when no other
/// endpoint has it. The services run as the workers role, with its grants.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class PatchStateTruthTests : IAsyncLifetime
{
    private const string Healthy = """
        "last_seen":"{seen}","subscription_status":"Active","missing_updates":{"critical":0,"other":0}
        """;

    private readonly WorkersFixture _fixture;
    private readonly List<string> _refusals = [];
    private readonly string _mailbox = $"patch-{Guid.NewGuid():N}@test.example";
    private readonly Handler _action1 = new();
    private Npgsql.NpgsqlDataSource _source = null!;
    private FleetoDbContextFactory _workers = null!;
    private Integration _integration = null!;

    public PatchStateTruthTests(WorkersFixture fixture) => _fixture = fixture;

    private DateTime Now => _fixture.Now;

    public async Task InitializeAsync()
    {
        await _fixture.Db.LoadTestLicenseAsync(1000);
        _source = await _fixture.WorkersRoleAsync();
        _workers = new FleetoDbContextFactory(FleetoDbContextFactory.BuildOptions(_source));
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.Integrations.RemoveRange(await db.Integrations.ToListAsync());
        await db.SaveChangesAsync();
        _integration = new Integration
        {
            Id = Guid.NewGuid(), Type = IntegrationType.Action1, Region = Action1Region.Europe, CredentialName = "api-key-truth@action1.com",
            Enabled = true, CreatedAt = Now, UpdatedAt = Now
        };
        _integration.EncryptedCredentials = IntegrationCredentials.Protect(_fixture.Db.SecretProtector, _integration.Id,
            new Action1Credentials(_integration.CredentialName, "truth-secret"));
        db.Integrations.Add(_integration);
        db.NotificationChannels.Add(new NotificationChannel
        {
            Id = Guid.NewGuid(), Name = "Truth " + _mailbox[..12], Recipients = _mailbox, MinimumSeverity = AlertSeverity.Warning, NotifyOnResolve = true,
            CreatedAt = Now, UpdatedAt = Now
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var table in _refusals)
        {
            await SqlAsync($"""DROP TRIGGER IF EXISTS test_refuse_truth ON "{table}" """);
        }

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.NotificationChannels.Where(c => c.Recipients == _mailbox).ExecuteDeleteAsync();
        db.Integrations.RemoveRange(await db.Integrations.ToListAsync());
        await db.SaveChangesAsync();
        await _fixture.Db.SetPatchManagerAsync(PatchManager.Action1);
        await _source.DisposeAsync();
    }

    private async Task SqlAsync(string sql)
    {
        await using var command = _fixture.Db.DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The database refuses rows of this endpoint in the table, as it refuses a value it cannot hold.</summary>
    private async Task RefuseAsync(string table, Guid endpointId)
    {
        _refusals.Add(table);
        await SqlAsync($"""
            CREATE OR REPLACE FUNCTION test_refuse_truth() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF to_jsonb(NEW)->>'EndpointId' = TG_ARGV[0] THEN RAISE EXCEPTION 'refused by the test' USING ERRCODE = '22021'; END IF;
              RETURN NEW;
            END $$;
            CREATE TRIGGER test_refuse_truth BEFORE INSERT OR UPDATE ON "{table}" FOR EACH ROW EXECUTE FUNCTION test_refuse_truth('{endpointId}');
            """);
    }

    private Action1ClientFactory Clients() =>
        new(_fixture.Db.SecretProtector, _fixture.Db.Time, NullLoggerFactory.Instance, 100_000, () => _action1);

    private Task SyncAsync() =>
        new PatchSyncService(_workers, _fixture.Db.Bus, Clients(), new AlertNotificationService(_fixture.Db.Time), _fixture.Db.Licenses,
            _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<PatchSyncService>.Instance).SyncAsync(force: true, CancellationToken.None);

    private Task<bool> RequestsAsync() =>
        new PatchRequestService(_workers, _fixture.Db.Bus, Clients(), new AlertNotificationService(_fixture.Db.Time), _fixture.Db.Licenses,
            _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<PatchRequestService>.Instance).RunAsync(CancellationToken.None);

    /// <summary>A client mapped to an organization of its own.</summary>
    private async Task<(Client Client, string Tenant)> ClientAsync()
    {
        var client = await _fixture.Db.CreateClientAsync();
        var tenant = "org-" + Guid.NewGuid().ToString("N")[..8];
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.IntegrationMappings.Add(new IntegrationMapping
        {
            Id = Guid.NewGuid(), IntegrationId = _integration.Id, ClientId = client.Id, ExternalTenantId = tenant, ExternalTenantName = tenant,
            CreatedAt = _fixture.Db.Time.GetUtcNow().UtcDateTime
        });
        await db.SaveChangesAsync();
        _fixture.Db.Time.Advance(TimeSpan.FromSeconds(1));
        return (client, tenant);
    }

    private async Task<(Endpoint Endpoint, string Action1Id)> EndpointAsync(Client client, string? action1Id = null, EndpointTier tier = EndpointTier.Managed)
    {
        action1Id ??= Guid.NewGuid().ToString();
        var site = await _fixture.Db.CreateSiteAsync(client.Id, "Site " + Guid.NewGuid().ToString("N")[..6]);
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, tier, "TRUTH-" + Guid.NewGuid().ToString("N")[..6]);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.InventorySnapshots.Add(new InventorySnapshot
        {
            EndpointId = endpoint.Id, ClientId = client.Id, ReceivedAt = Now, Hash = Guid.NewGuid().ToString("N"), Action1AgentId = action1Id
        });
        await db.SaveChangesAsync();
        return (endpoint, action1Id);
    }

    private void Report(string tenant, string action1Id, string fields = Healthy) =>
        _action1.Endpoints[(tenant, action1Id)] = fields.Replace("{seen}", Now.AddMinutes(-5).ToString("yyyy-MM-dd_HH-mm-ss"), StringComparison.Ordinal);

    private async Task<EndpointPatchState?> StateAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.EndpointPatchStates.AsNoTracking().SingleOrDefaultAsync(s => s.EndpointId == endpoint.Id);
    }

    private async Task<Alert?> OpenAlertAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Alerts.AsNoTracking().SingleOrDefaultAsync(a =>
            a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState && a.State != AlertState.Resolved);
    }

    private async Task<List<string>> MailAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.OutboxEmails.AsNoTracking().Where(e => e.ToAddress == _mailbox).OrderBy(e => e.CreatedAt).Select(e => e.Subject).ToListAsync();
    }

    [Theory]
    [InlineData("\"last_seen\":\"{seen}\",\"missing_updates\":{\"critical\":0,\"other\":0}")]
    [InlineData("\"last_seen\":\"{seen}\",\"subscription_status\":\"Suspended\",\"missing_updates\":{\"critical\":0,\"other\":0}")]
    [InlineData("\"last_seen\":\"last week\",\"subscription_status\":\"Active\",\"missing_updates\":{\"critical\":0,\"other\":0}")]
    [InlineData("\"last_seen\":\"2099-01-01_00-00-00\",\"subscription_status\":\"Active\",\"missing_updates\":{\"critical\":0,\"other\":0}")]
    public async Task What_Action1_leaves_out_keeps_an_open_alert_open_and_is_not_up_to_date(string answer)
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        Report(tenant, id, Healthy.Replace("Active", "Inactive", StringComparison.Ordinal));
        await SyncAsync();
        var opened = await OpenAlertAsync(endpoint);
        Assert.NotNull(opened);
        // The people who get alerts hear about it.
        Assert.Contains(opened.Title, await MailAsync());

        Report(tenant, id, answer);
        await SyncAsync();

        Assert.Equal(opened.Id, (await OpenAlertAsync(endpoint))?.Id);
        var state = (await StateAsync(endpoint))!;
        Assert.NotNull(state.ScanFailingSince);
        Assert.False(PatchStateRules.IsUpToDate(state, action1Enabled: true, Now));

        // Everything known and good: now it resolves.
        Report(tenant, id);
        await SyncAsync();
        Assert.Null(await OpenAlertAsync(endpoint));
        Assert.True(PatchStateRules.IsUpToDate((await StateAsync(endpoint))!, action1Enabled: true, Now));
    }

    [Fact]
    public async Task What_stays_unknown_for_more_than_a_week_opens_the_alert()
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        Report(tenant, id, "\"name\":\"nothing else\"");
        _action1.FailDetailOf.Add(id);
        await SyncAsync();
        Assert.Null(await OpenAlertAsync(endpoint));

        _fixture.Db.Time.Advance(PatchStateRules.UnknownAfter + TimeSpan.FromHours(1));
        await SyncAsync();

        var alert = await OpenAlertAsync(endpoint);
        Assert.NotNull(alert);
        Assert.Contains("is unknown since", alert.Title);
        Assert.Contains(alert.Title, await MailAsync());
    }

    [Fact]
    public async Task Counts_Action1_leaves_out_are_never_stored_as_nothing_missing()
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        Report(tenant, id, Healthy.Replace("\"other\":0", "\"other\":4", StringComparison.Ordinal));
        await SyncAsync();
        Assert.Equal(4, (await StateAsync(endpoint))!.MissingOther);

        // Without counts and without the list: what was read before stays, and says it is not current.
        Report(tenant, id, "\"last_seen\":\"{seen}\",\"subscription_status\":\"Active\"");
        _action1.FailDetailOf.Add(id);
        await SyncAsync();
        var state = (await StateAsync(endpoint))!;
        Assert.Equal(4, state.MissingOther);
        Assert.False(PatchStateRules.IsCurrent(state, action1Enabled: true, Now));

        // With the list, the counts come from the list and the state is current again.
        _action1.FailDetailOf.Clear();
        await SyncAsync();
        state = (await StateAsync(endpoint))!;
        Assert.Equal((1, 0), (state.MissingCritical, state.MissingOther));
        Assert.True(PatchStateRules.IsCurrent(state, action1Enabled: true, Now));
    }

    [Theory]
    [InlineData("other-organization", true)]
    [InlineData("unmapped", true)]
    [InlineData("removed", true)]
    [InlineData("switched-off", false)]
    public async Task A_state_nobody_reads_any_more_is_forgotten_and_one_of_a_paused_integration_stays(string change, bool forgotten)
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        Report(tenant, id, Healthy.Replace("Active", "Inactive", StringComparison.Ordinal));
        await SyncAsync();
        Assert.NotNull(await OpenAlertAsync(endpoint));

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var mapping = await db.IntegrationMappings.SingleAsync(m => m.ClientId == client.Id);
            var integration = await db.Integrations.SingleAsync();
            switch (change)
            {
                case "other-organization": mapping.ExternalTenantId = "org-elsewhere"; break;
                case "unmapped": db.IntegrationMappings.Remove(mapping); break;
                case "removed": db.Integrations.Remove(integration); break;
                default: integration.Enabled = false; break;
            }

            await db.SaveChangesAsync();
        }

        await SyncAsync();

        Assert.Equal(forgotten, await StateAsync(endpoint) is null);
        Assert.Equal(forgotten, await OpenAlertAsync(endpoint) is null);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        // The Action1 agent still runs there, so Fleeto does not start patching next to it.
        Assert.Equal(EndpointPatchEngine.Action1, await PatchEngines.Query(read, allowsManaged: true).Where(e => e.EndpointId == endpoint.Id).Select(e => e.Engine).SingleAsync());
        Assert.Equal(forgotten, await read.ConfigChangeEvents.AnyAsync(e => e.ScopeId == endpoint.Id));
        if (!forgotten)
        {
            Assert.False(PatchStateRules.IsCurrent((await StateAsync(endpoint))!, action1Enabled: false, Now));
            return;
        }

        // Once the agent is gone nothing keeps the endpoint out of patching by Fleeto.
        await read.InventorySnapshots.Where(i => i.EndpointId == endpoint.Id).ExecuteUpdateAsync(i => i.SetProperty(x => x.Action1AgentId, ""));
        await read.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(e => e.SetProperty(x => x.OsPlatform, "windows").SetProperty(x => x.OsName, "Windows 11 Pro"));
        Assert.Equal(EndpointPatchEngine.Fleeto, await PatchEngines.Query(read, allowsManaged: true).Where(e => e.EndpointId == endpoint.Id).Select(e => e.Engine).SingleAsync());
    }

    [Fact]
    public async Task One_organization_that_cannot_be_stored_or_read_holds_up_no_other_and_stays_visible()
    {
        var (first, firstTenant) = await ClientAsync();
        var (refused, refusedId) = await EndpointAsync(first);
        var (_, unreadableTenant) = await ClientAsync();
        var (last, lastTenant) = await ClientAsync();
        var (fine, fineId) = await EndpointAsync(last);
        Report(firstTenant, refusedId);
        Report(lastTenant, fineId);
        _action1.FailListingOf.Add(unreadableTenant);
        await RefuseAsync("EndpointPatchStates", refused.Id);

        await SyncAsync();

        Assert.Null(await StateAsync(refused));
        Assert.NotNull(await StateAsync(fine));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var mappings = await db.IntegrationMappings.AsNoTracking().ToDictionaryAsync(m => m.ExternalTenantId);
            Assert.Contains("could not store the patch state", mappings[firstTenant].PatchReadError);
            Assert.NotNull(mappings[unreadableTenant].PatchReadError);
            Assert.NotNull(mappings[unreadableTenant].PatchReadFailingSince);
            Assert.Null(mappings[unreadableTenant].PatchReadAt);
            Assert.Null(mappings[lastTenant].PatchReadError);
            Assert.NotNull(mappings[lastTenant].PatchReadAt);
            var integration = await db.Integrations.AsNoTracking().SingleAsync();
            // The pass counts as done, so the next one starts at the interval and not every few minutes.
            Assert.Equal(IntegrationStatus.Failing, integration.Status);
            Assert.NotNull(integration.PatchSyncedAt);
            (await db.Integrations.SingleAsync()).SyncRequestedAt = Now;
            await db.SaveChangesAsync();
        }

        // Refreshing the organizations works, and does not hide that the patch state of two of them is not read.
        await new IntegrationSyncService(_workers, _fixture.Db.Bus, Clients(), _fixture.Heartbeat(), _fixture.Db.Time,
            NullLogger<IntegrationSyncService>.Instance).SyncAsync(CancellationToken.None);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        var after = await read.Integrations.AsNoTracking().SingleAsync();
        Assert.Null(after.SyncRequestedAt);
        Assert.Equal(IntegrationStatus.Failing, after.Status);
        Assert.Contains("patch state of organization", after.StatusMessage);
    }

    [Fact]
    public async Task A_listing_that_leaves_an_endpoint_out_without_saying_so_forgets_nothing()
    {
        var (client, tenant) = await ClientAsync();
        var (kept, keptId) = await EndpointAsync(client);
        var (other, otherId) = await EndpointAsync(client);
        Report(tenant, keptId);
        Report(tenant, otherId);
        await SyncAsync();

        // Listed twice in the place of the other one, as a listing that changes between two pages gives.
        _action1.Endpoints.Remove((tenant, otherId));
        _action1.Endpoints[(tenant, keptId.ToUpperInvariant())] = _action1.Endpoints[(tenant, keptId)];
        await SyncAsync();
        Assert.NotNull(await StateAsync(other));

        // A complete listing without it: gone.
        _action1.Endpoints.Remove((tenant, keptId.ToUpperInvariant()));
        await SyncAsync();
        Assert.NotNull(await StateAsync(kept));
        Assert.Null(await StateAsync(other));
    }

    [Fact]
    public async Task The_missing_updates_are_read_one_client_in_turn_critical_first_and_a_failing_endpoint_goes_to_the_back()
    {
        const string critical = "\"last_seen\":\"{seen}\",\"subscription_status\":\"Active\",\"missing_updates\":{\"critical\":1,\"other\":0}";
        var other = critical.Replace("\"critical\":1,\"other\":0", "\"critical\":0,\"other\":3", StringComparison.Ordinal);
        var (big, bigTenant) = await ClientAsync();
        var bigIds = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var (_, id) = await EndpointAsync(big);
            Report(bigTenant, id, i == 2 ? critical : other);
            bigIds.Add(id);
        }

        var (small, smallTenant) = await ClientAsync();
        var (_, smallId) = await EndpointAsync(small);
        Report(smallTenant, smallId, other);
        _action1.FailDetailOf.Add(bigIds[2]);

        await SyncAsync();
        Assert.Equal([bigIds[2], smallId], _action1.DetailCalls.Take(2));
        Assert.Equal(4, _action1.DetailCalls.Count);

        // A new critical one goes before everything that was tried, also before the one that failed.
        _action1.DetailCalls.Clear();
        _fixture.Db.Time.Advance(TimeSpan.FromHours(4));
        var (_, added) = await EndpointAsync(big);
        Report(bigTenant, added, critical);
        await SyncAsync();
        Assert.Equal(added, _action1.DetailCalls[0]);
    }

    [Fact]
    public async Task Only_an_endpoint_read_in_this_pass_gives_the_missing_updates_check_a_result()
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        await _fixture.CreateCheckAsync(new Site { Id = endpoint.SiteId, ClientId = client.Id }, CheckType.MissingUpdates, warning: 1, critical: 5);
        async Task<int> ResultsAsync()
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            return await db.CheckResults.CountAsync(r => r.EndpointId == endpoint.Id);
        }

        Report(tenant, id);
        await SyncAsync();
        Assert.Equal(1, await ResultsAsync());

        _fixture.Db.Time.Advance(TimeSpan.FromHours(4));
        _action1.FailListingOf.Add(tenant);
        await SyncAsync();
        Assert.Equal(1, await ResultsAsync());

        // Seen last more than a week ago: what it said then is not a result of today.
        _action1.FailListingOf.Clear();
        _action1.Endpoints[(tenant, id)] = Healthy.Replace("{seen}", Now.AddDays(-8).ToString("yyyy-MM-dd_HH-mm-ss"), StringComparison.Ordinal);
        await SyncAsync();
        Assert.Equal(1, await ResultsAsync());
    }

    private async Task<Guid> RequestAsync(Endpoint endpoint, PatchRequestKind kind, Guid userId, string tenant = "", string action1Id = "")
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var request = new PatchRequest
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Kind = kind, ExternalTenantId = tenant,
            ExternalEndpointId = action1Id, RequestedByUserId = userId, RequestedByName = "Tech", RequestedAt = Now
        };
        db.PatchRequests.Add(request);
        await db.SaveChangesAsync();
        _fixture.Db.Time.Advance(TimeSpan.FromSeconds(1));
        return request.Id;
    }

    private async Task<PatchRequest> RequestAsync(Guid id)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.PatchRequests.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    [Fact]
    public async Task A_request_that_cannot_be_stored_ends_with_a_reason_and_the_next_one_is_carried_out()
    {
        var (client, tenant) = await ClientAsync();
        var (refused, refusedId) = await EndpointAsync(client);
        var (fine, fineId) = await EndpointAsync(client);
        Report(tenant, refusedId);
        Report(tenant, fineId);
        await RefuseAsync("EndpointPatchStates", refused.Id);
        var first = await RequestAsync(refused, PatchRequestKind.Sync, Guid.NewGuid());
        var second = await RequestAsync(fine, PatchRequestKind.Sync, Guid.NewGuid());

        await RequestsAsync();

        var ended = await RequestAsync(first);
        Assert.NotNull(ended.CompletedAt);
        Assert.Contains("could not be stored", ended.Failure);
        var done = await RequestAsync(second);
        Assert.True(done.CompletedAt is not null && done.Failure is null, done.Failure);
        Assert.NotNull(await StateAsync(fine));
    }

    [Theory]
    [InlineData("same-client")]
    [InlineData("other-client")]
    [InlineData("agent-only")]
    [InlineData("role-lost")]
    [InlineData("group-lost")]
    [InlineData("allowed")]
    public async Task Removing_the_agent_is_judged_again_right_before_it_is_asked(string variant)
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        Report(tenant, id);
        await SyncAsync();
        var role = variant == "role-lost" ? FleetoRoles.ReadOnly : FleetoRoles.Technician;
        // A technician with a group, so the groups are read as the workers role.
        var user = await _fixture.Db.CreateUserAsync(role, allClients: false);
        if (variant != "group-lost")
        {
            await _fixture.Db.CreateGroupAsync(user.Id, clientId: client.Id);
        }

        Endpoint? other = variant switch
        {
            "same-client" => (await EndpointAsync(client, id.ToUpperInvariant())).Endpoint,
            "other-client" => (await EndpointAsync((await ClientAsync()).Client, id)).Endpoint,
            "agent-only" => (await EndpointAsync(client, id, EndpointTier.AgentOnly)).Endpoint,
            _ => null
        };
        var request = await RequestAsync(endpoint, PatchRequestKind.RemoveAgent, user.Id, tenant, id);

        await RequestsAsync();

        var ended = await RequestAsync(request);
        Assert.NotNull(ended.CompletedAt);
        if (variant == "allowed")
        {
            Assert.Null(ended.Failure);
            Assert.Equal([id], _action1.Deleted);
            return;
        }

        Assert.Empty(_action1.Deleted);
        Assert.NotNull(await StateAsync(endpoint));
        Assert.Contains(other is null ? "may no longer remove the Action1 agent" : "has the same Action1 agent", ended.Failure);
        // The reason names a machine of this client only.
        Assert.Equal(variant is "same-client" or "agent-only", other is not null && ended.Failure!.Contains(other.Hostname, StringComparison.Ordinal));
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.PatchAgentRemovalEnded && a.TargetId == endpoint.Id.ToString()));
    }

    private async Task<Guid> OperationAsync(string tenant, string action1Id, Endpoint endpoint, bool named = true)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var operation = new IntegrationOperation
        {
            Id = Guid.NewGuid(), IntegrationId = _integration.Id, Kind = IntegrationOperationKind.RemoveEndpoint, ExternalTenantId = tenant,
            ExternalEndpointId = action1Id, Name = endpoint.Hostname, NextAttemptAt = Now, CreatedAt = Now, ClaimedByEndpointId = named ? endpoint.Id : null
        };
        db.IntegrationOperations.Add(operation);
        await db.SaveChangesAsync();
        return operation.Id;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_that_waited_is_not_carried_out_once_the_endpoint_is_managed_again(bool named)
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        Report(tenant, id);
        // Queued when the endpoint went to agent-only; it is managed again by now. A removal of 0.9.0 names only the host.
        var operationId = await OperationAsync(tenant, id, endpoint, named);

        await RequestsAsync();
        await RequestsAsync();

        Assert.Empty(_action1.Deleted);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var stopped = await db.IntegrationOperations.AsNoTracking().SingleAsync(o => o.Id == operationId);
        Assert.True(stopped.IsStopped);
        Assert.Contains("is managed again", stopped.LastError);
        Assert.Equal(1, await db.AuditEntries.CountAsync(a => a.Action == AuditActions.PatchAgentRemovalEnded &&
                                                             (a.TargetId == endpoint.Id.ToString() || a.TargetId == id)));
    }

    [Fact]
    public async Task An_instance_that_patches_with_Fleeto_still_removes_the_agent_of_a_managed_endpoint()
    {
        var (client, tenant) = await ClientAsync();
        var (endpoint, id) = await EndpointAsync(client);
        Report(tenant, id);
        await _fixture.Db.SetPatchManagerAsync(PatchManager.Fleeto);
        await OperationAsync(tenant, id, endpoint);
        await RequestsAsync();

        Assert.Equal([id], _action1.Deleted);
    }

    [Fact]
    public async Task A_removal_whose_outcome_cannot_be_stored_waits_and_the_next_one_is_carried_out()
    {
        var (client, tenant) = await ClientAsync();
        var (refused, refusedId) = await EndpointAsync(client, tier: EndpointTier.AgentOnly);
        var (fine, fineId) = await EndpointAsync(client, tier: EndpointTier.AgentOnly);
        await RefuseAsync("Action1AgentInstallStates", refused.Id);
        var first = await OperationAsync(tenant, refusedId, refused);
        _fixture.Db.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await OperationAsync(tenant, fineId, fine);

        await RequestsAsync();

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var waiting = await db.IntegrationOperations.AsNoTracking().SingleAsync(o => o.Id == first);
        Assert.Contains("could not store the outcome", waiting.LastError);
        Assert.True(waiting.NextAttemptAt > Now);
        Assert.False(await db.IntegrationOperations.AnyAsync(o => o.Id == second));
    }

    [Fact]
    public async Task The_rule_of_what_is_current_is_the_same_in_a_query()
    {
        var client = await _fixture.Db.CreateClientAsync();
        var expected = new Dictionary<Guid, EndpointPatchState>();
        var now = new DateTime(Now.Ticks / 10 * 10, DateTimeKind.Utc);
        DateTime?[] contacts = [null, now, now.AddDays(-6), now.AddDays(-8), now.AddHours(20), now.AddDays(2)];
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var contact in contacts)
            {
                foreach (var (engine, coverage, unknown) in new[]
                         {
                             (PatchEngine.Action1, PatchCoverage.Active, false), (PatchEngine.Action1, PatchCoverage.Inactive, false),
                             (PatchEngine.Action1, PatchCoverage.Active, true), (PatchEngine.Fleeto, PatchCoverage.Active, false),
                             (PatchEngine.Fleeto, PatchCoverage.Active, true)
                         })
                {
                    var (endpoint, _) = await EndpointAsync(client);
                    var state = new EndpointPatchState
                    {
                        EndpointId = endpoint.Id, ClientId = client.Id, Engine = engine, Coverage = coverage, ProductLastSeenAt = contact,
                        ScanFailingSince = unknown ? now : null, ExternalTenantId = "x", ExternalEndpointId = engine == PatchEngine.Action1 ? "x" : "", UpdatedAt = now
                    };
                    db.EndpointPatchStates.Add(state);
                    expected.Add(endpoint.Id, state);
                }
            }

            await db.SaveChangesAsync();
        }

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        foreach (var enabled in new[] { true, false })
        {
            var current = await read.EndpointPatchStates.Where(s => s.ClientId == client.Id).Where(PatchStateRules.Current(enabled, now))
                .Select(s => s.EndpointId).ToListAsync();
            Assert.Equal(expected.Where(e => PatchStateRules.IsCurrent(e.Value, enabled, now)).Select(e => e.Key).Order(), current.Order());
        }
    }

    [Fact]
    public async Task An_organization_that_is_not_read_for_two_days_is_a_problem_of_the_instance()
    {
        var (_, tenant) = await ClientAsync();
        _action1.FailListingOf.Add(tenant);
        await SyncAsync();
        var health = new InstanceHealthService(_fixture.Db.DbFactory, _fixture.Settings(), new HostMetricsReader(),
            _fixture.Clock(), _fixture.Heartbeat(), _fixture.Db.Bus, _fixture.Db.Time, NullLogger<InstanceHealthService>.Instance);
        async Task<bool> OpenAsync() =>
            (await health.SampleAsync(HostHealth.Unknown, CancellationToken.None)).Any(f => f.Key == "workers.action1");

        Assert.False(await OpenAsync());
        _fixture.Db.Time.Advance(PatchStateRules.OrganizationUnreadAfter + TimeSpan.FromHours(1));
        await SyncAsync();
        Assert.True(await OpenAsync());

        _action1.FailListingOf.Clear();
        await SyncAsync();
        Assert.False(await OpenAsync());
    }

    /// <summary>Action1 with organizations, their endpoints and one critical missing update for every endpoint asked in detail.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        public Dictionary<(string Tenant, string Id), string> Endpoints { get; } = [];
        public HashSet<string> FailListingOf { get; } = [];
        public HashSet<string> FailDetailOf { get; } = [];
        public List<string> DetailCalls { get; } = [];
        public List<string> Deleted { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var parts = path[(path.IndexOf("/api/3.0/", StringComparison.Ordinal) + "/api/3.0/".Length)..].Split('/');
            if (parts[0] == "oauth2")
            {
                return Json("""{"access_token":"token","expires_in":3600}""");
            }

            if (parts[0] == "organizations")
            {
                return Json(List(Endpoints.Keys.Select(k => k.Tenant).Concat(FailListingOf).Distinct().Select(t => $$"""{"id":"{{t}}","name":"{{t}}"}""")));
            }

            if (parts is ["endpoints", "managed", var tenant, ..])
            {
                if (parts.Length == 3)
                {
                    return FailListingOf.Contains(tenant)
                        ? Refused()
                        : Json(List(Endpoints.Where(e => e.Key.Tenant == tenant).Select(e => $$"""{"id":"{{e.Key.Id}}",{{e.Value}}}""")));
                }

                if (request.Method == HttpMethod.Delete)
                {
                    Deleted.Add(parts[3]);
                    return Json("{}");
                }

                if (parts.Length == 5)
                {
                    DetailCalls.Add(parts[3]);
                    return FailDetailOf.Contains(parts[3])
                        ? Refused()
                        : Json(List(["""{"id":"u-1","name":"Update","versions":[{"version":"1","security_severity":"Critical","release_date":"2026-10-08"}]}"""]));
                }

                if (Endpoints.TryGetValue((tenant, parts[3]), out var fields))
                {
                    return Json($$"""{"id":"{{parts[3]}}",{{fields}}}""");
                }
            }

            return Json("""{"user_message":"Not found"}""", HttpStatusCode.NotFound);
        }

        private static string List(IEnumerable<string> items)
        {
            var list = items.ToList();
            return $$"""{"items":[{{string.Join(",", list)}}],"total_items":{{list.Count}}}""";
        }

        private static Task<HttpResponseMessage> Refused() => Json("""{"user_message":"Bad request"}""", HttpStatusCode.BadRequest);

        private static Task<HttpResponseMessage> Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task Removals_that_wait_for_the_integration_never_keep_the_loop_going()
    {
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.Enabled, false));
            for (var i = 0; i < 8; i++)
            {
                db.IntegrationOperations.Add(new IntegrationOperation
                {
                    Id = Guid.NewGuid(), IntegrationId = _integration.Id, Kind = IntegrationOperationKind.RemoveEndpoint, ExternalTenantId = "org",
                    ExternalEndpointId = "wait-" + i, Name = "WS", CreatedAt = _fixture.Now, NextAttemptAt = _fixture.Now
                });
            }

            await db.SaveChangesAsync();
        }

        Assert.False(await RequestsAsync());
        await using var check = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(8, await check.IntegrationOperations.Where(o => o.ExternalEndpointId.StartsWith("wait-")).ExecuteDeleteAsync());
        await check.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.Enabled, true));
    }
}
