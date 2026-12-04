using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Online state and last seen (0.9.0, ARCHITECTURE.md §4): the workers watch the heartbeat of the gateway instead of every endpoint. A
/// stopped gateway takes every agent and watchdog offline at its last sweep and opens one outage; a live one leaves online endpoints alone,
/// however long ago they connected; a restart is recorded once, also one the workers did not see; many endpoints of several clients dropping
/// at once is a mass disconnect. The endpoints an outage disconnected get no offline alert until its margin passed, then with their real
/// offline time, while an endpoint that dropped on its own gets its alert as always. The SQL and C# rule agree.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class GatewayOutageTests : IAsyncLifetime
{
    private readonly WorkersFixture _fixture;

    public GatewayOutageTests(WorkersFixture fixture)
    {
        _fixture = fixture;
    }

    // The heartbeat row and the outages are instance-wide: every test starts and ends without them, so other tests see no outage.
    public Task InitializeAsync() => ClearAsync();

    public Task DisposeAsync() => ClearAsync();

    private async Task ClearAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.GatewayOutages.ExecuteDeleteAsync();
        await db.GatewayHeartbeats.ExecuteDeleteAsync();
    }

    private async Task HeartbeatAsync(Guid bootId, DateTime startedAt, DateTime sweptAt, int agents = 10, Guid? previousBoot = null,
        DateTime? previousSweptAt = null)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.GatewayHeartbeats.ExecuteDeleteAsync();
        db.GatewayHeartbeats.Add(new GatewayHeartbeat
        {
            Id = GatewayHeartbeat.SingletonId, BootId = bootId, StartedAt = startedAt, SweptAt = sweptAt, Agents = agents,
            PreviousBootId = previousBoot, PreviousSweptAt = previousSweptAt, PreviousAgents = previousBoot is null ? 0 : agents
        });
        await db.SaveChangesAsync();
    }

    private async Task SetAsync(Guid endpointId, bool online, DateTime? lastSeen, bool watchdogOnline = false, DateTime? watchdogSeen = null,
        DateTime? updatedAt = null)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpointId).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.IsOnline, online)
            .SetProperty(e => e.LastSeenAt, lastSeen)
            .SetProperty(e => e.WatchdogOnline, watchdogOnline)
            .SetProperty(e => e.WatchdogLastSeenAt, watchdogSeen)
            .SetProperty(e => e.UpdatedAt, updatedAt ?? _fixture.Now.AddDays(-1)));
    }

    private async Task<Endpoint> ReadAsync(Guid endpointId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpointId);
    }

    private async Task<List<GatewayOutage>> OutagesAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.GatewayOutages.AsNoTracking().OrderBy(o => o.Id).ToListAsync();
    }

    private async Task<List<Alert>> OfflineAlertsAsync(Guid endpointId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Alerts.AsNoTracking().Where(a => a.EndpointId == endpointId && a.Kind == AlertKind.Offline).ToListAsync();
    }

    [Fact]
    public async Task A_stopped_gateway_takes_every_agent_and_watchdog_offline_at_its_last_sweep_and_opens_one_outage()
    {
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, hostname: "WS-GATEWAY-GONE");
        await SetAsync(endpoint.Id, true, _fixture.Now.AddHours(-2), watchdogOnline: true, watchdogSeen: _fixture.Now.AddHours(-2));
        var boot = Guid.NewGuid();
        var sweptAt = _fixture.Now.AddMinutes(-2);
        await HeartbeatAsync(boot, _fixture.Now.AddDays(-1), sweptAt, agents: 37);

        var health = _fixture.EndpointHealth();
        var marked = await health.CheckGatewayAsync(CancellationToken.None);
        await health.CheckGatewayAsync(CancellationToken.None);

        Assert.Contains(endpoint.Id, marked);
        var stored = await ReadAsync(endpoint.Id);
        Assert.False(stored.IsOnline);
        Assert.False(stored.WatchdogOnline);
        Assert.Equal(sweptAt, stored.LastSeenAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(sweptAt, stored.WatchdogLastSeenAt!.Value, TimeSpan.FromMilliseconds(1));
        var outage = Assert.Single(await OutagesAsync());
        Assert.Equal((GatewayOutageCause.GatewayStopped, boot, 37), (outage.Cause, outage.BootId!.Value, outage.ConnectedBefore));
        Assert.Equal(sweptAt, outage.StartedAt, TimeSpan.FromMilliseconds(1));
        Assert.Null(outage.EndedAt);
        Assert.Contains(endpoint.Id.ToString(), _fixture.Db.Bus.PayloadsFor(NotificationChannels.EndpointStatus));
    }

    [Fact]
    public async Task A_live_gateway_leaves_online_endpoints_alone_however_long_ago_they_connected()
    {
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, hostname: "WS-CONNECTED-LONG");
        await SetAsync(endpoint.Id, true, _fixture.Now.AddDays(-3), watchdogOnline: true, watchdogSeen: _fixture.Now.AddDays(-3));
        await HeartbeatAsync(Guid.NewGuid(), _fixture.Now.AddDays(-4), _fixture.Now.AddSeconds(-12));

        var marked = await _fixture.EndpointHealth().CheckGatewayAsync(CancellationToken.None);

        Assert.DoesNotContain(endpoint.Id, marked);
        var stored = await ReadAsync(endpoint.Id);
        Assert.True(stored.IsOnline);
        Assert.True(stored.WatchdogOnline);
        Assert.Empty(await OutagesAsync());
    }

    [Fact]
    public async Task Without_a_heartbeat_row_nothing_is_judged()
    {
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, hostname: "WS-NO-GATEWAY-YET");
        await SetAsync(endpoint.Id, true, _fixture.Now.AddDays(-3));

        Assert.Empty(await _fixture.EndpointHealth().CheckGatewayAsync(CancellationToken.None));
        Assert.True((await ReadAsync(endpoint.Id)).IsOnline);
    }

    [Fact]
    public async Task The_alerts_an_outage_holds_back_open_after_its_margin_with_the_real_offline_time()
    {
        await _fixture.Db.LoadTestLicenseAsync(1000);
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var disconnected = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-OUTAGE");
        var onItsOwn = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-OWN-PROBLEM");
        await SetAsync(disconnected.Id, true, _fixture.Now.AddHours(-1));
        await SetAsync(onItsOwn.Id, false, _fixture.Now.AddMinutes(-40));
        var oldBoot = Guid.NewGuid();
        var sweptAt = _fixture.Now.AddMinutes(-20);
        await HeartbeatAsync(oldBoot, _fixture.Now.AddDays(-1), sweptAt);

        var health = _fixture.EndpointHealth();
        await health.CheckGatewayAsync(CancellationToken.None);
        await health.UpdateOfflineAlertsAsync(CancellationToken.None);

        // Offline for 20 minutes, past the delay of 10, but the outage lasts.
        Assert.Empty(await OfflineAlertsAsync(disconnected.Id));
        Assert.Single(await OfflineAlertsAsync(onItsOwn.Id));

        // The gateway started again a minute ago: the outage ends at its start, and the alerts wait 5 minutes from when the workers saw it.
        var newBoot = Guid.NewGuid();
        var startedAt = _fixture.Now.AddMinutes(-1);
        await HeartbeatAsync(newBoot, startedAt, _fixture.Now, previousBoot: oldBoot, previousSweptAt: sweptAt);
        await health.CheckGatewayAsync(CancellationToken.None);
        await health.CheckGatewayAsync(CancellationToken.None);

        var outage = Assert.Single(await OutagesAsync());
        Assert.Equal(startedAt, outage.EndedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(_fixture.Now + GatewayOutageRules.AlertMargin, outage.AlertsFrom!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(newBoot, outage.EndedByBootId);
        await health.UpdateOfflineAlertsAsync(CancellationToken.None);
        Assert.Empty(await OfflineAlertsAsync(disconnected.Id));

        _fixture.Db.Time.Advance(GatewayOutageRules.AlertMargin);
        await health.UpdateOfflineAlertsAsync(CancellationToken.None);

        var alert = Assert.Single(await OfflineAlertsAsync(disconnected.Id));
        Assert.Equal(Fleeto.Workers.Endpoints.EndpointHealthService.OfflineTitle("SRV-OUTAGE", sweptAt), alert.Title);
    }

    [Fact]
    public async Task A_restart_the_workers_did_not_see_is_recorded_once_from_the_last_sweep_of_the_previous_run()
    {
        var oldBoot = Guid.NewGuid();
        var newBoot = Guid.NewGuid();
        var previousSweptAt = _fixture.Now.AddSeconds(-40);
        var startedAt = _fixture.Now.AddSeconds(-20);
        await HeartbeatAsync(newBoot, startedAt, _fixture.Now, agents: 0, previousBoot: oldBoot, previousSweptAt: previousSweptAt);

        var health = _fixture.EndpointHealth();
        await health.CheckGatewayAsync(CancellationToken.None);
        await health.CheckGatewayAsync(CancellationToken.None);

        var outage = Assert.Single(await OutagesAsync());
        Assert.Equal((GatewayOutageCause.GatewayRestarted, oldBoot, newBoot), (outage.Cause, outage.BootId!.Value, outage.EndedByBootId!.Value));
        Assert.Equal(previousSweptAt, outage.StartedAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal(startedAt, outage.EndedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(startedAt + GatewayOutageRules.AlertMargin, outage.AlertsFrom!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Contains(string.Empty, _fixture.Db.Bus.PayloadsFor(NotificationChannels.InstanceHealth));
    }

    [Fact]
    public async Task Many_endpoints_of_several_clients_dropping_at_once_is_a_mass_disconnect_that_ends_when_most_are_back()
    {
        // Older rows of other tests must not count as recent disconnects.
        _fixture.Db.Time.Advance(TimeSpan.FromHours(2));
        var now = _fixture.Now;
        // Endpoints other tests left online would change the share that dropped.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.ExecuteUpdateAsync(s => s.SetProperty(e => e.IsOnline, false).SetProperty(e => e.UpdatedAt, now.AddDays(-1)));
        }

        await HeartbeatAsync(Guid.NewGuid(), now.AddDays(-1), now.AddSeconds(-5));
        var dropped = new List<Guid>();
        for (var c = 0; c < 3; c++)
        {
            var (_, site) = await _fixture.CreateClientAndSiteAsync();
            for (var i = 0; i < 20; i++)
            {
                var endpoint = await _fixture.Db.CreateEndpointAsync(site, hostname: $"WS-MASS-{c}-{i}");
                await SetAsync(endpoint.Id, false, now.AddSeconds(-30), updatedAt: now.AddSeconds(-20));
                dropped.Add(endpoint.Id);
            }
        }

        var health = _fixture.EndpointHealth();
        await health.CheckGatewayAsync(CancellationToken.None);

        var outage = Assert.Single(await OutagesAsync());
        Assert.Equal(GatewayOutageCause.MassDisconnect, outage.Cause);
        Assert.True(outage.Endpoints >= 60);
        Assert.True(outage.Clients >= 3);
        Assert.Null(outage.EndedAt);

        foreach (var id in dropped.Take(55))
        {
            await SetAsync(id, true, now);
        }

        await HeartbeatAsync(Guid.NewGuid(), now.AddDays(-1), now);
        await health.CheckGatewayAsync(CancellationToken.None);

        var ended = Assert.Single(await OutagesAsync());
        Assert.Equal(now, ended.EndedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(now + GatewayOutageRules.AlertMargin, ended.AlertsFrom!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task The_sql_and_the_csharp_rule_for_holding_an_alert_back_agree()
    {
        var now = _fixture.Now;
        var outages = new[]
        {
            new OutageState(GatewayOutageCause.GatewayStopped, now.AddMinutes(-20), null, null, 10, 0, 0),
            new OutageState(GatewayOutageCause.GatewayRestarted, now.AddMinutes(-20), now.AddMinutes(-2), now.AddMinutes(3), 10, 0, 0),
            new OutageState(GatewayOutageCause.MassDisconnect, now.AddMinutes(-20), now.AddMinutes(-10), now.AddMinutes(-5), 10, 60, 3)
        };
        var sinces = new[] { -40, -27, -25, -20, -5, -2, -1, 0 }.Select(m => now.AddMinutes(m)).ToArray();

        foreach (var outage in outages)
        {
            await ClearAsync();
            await using (var db = _fixture.Db.DbFactory.CreateSystem())
            {
                db.GatewayOutages.Add(new GatewayOutage
                {
                    Cause = outage.Cause, StartedAt = outage.StartedAt, EndedAt = outage.EndedAt, AlertsFrom = outage.AlertsFrom,
                    ConnectedBefore = outage.ConnectedBefore
                });
                await db.SaveChangesAsync();
            }

            foreach (var since in sinces)
            {
                await using var db = _fixture.Db.DbFactory.CreateSystem();
                var sql = await db.Database.SqlQueryRaw<bool>("SELECT " + GatewayOutageRules.HoldsAlertSql("@since::timestamptz") + " AS \"Value\"",
                    new NpgsqlParameter("since", since), new NpgsqlParameter("now", now)).SingleAsync();
                Assert.True(GatewayOutageRules.HoldsAlert(outage, since, now) == sql, $"{outage.Cause} offline since {since:u}: SQL says {sql}");
            }
        }
    }
}
