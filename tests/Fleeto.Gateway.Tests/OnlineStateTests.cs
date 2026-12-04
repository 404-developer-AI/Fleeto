using Fleeto.Core.Entities;
using Fleeto.Gateway.Sessions;
using Fleeto.Protocol.Agent.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// Online state and last seen (0.9.0, ARCHITECTURE.md §4): the gateway writes the endpoint row only when the state changes, never per
/// heartbeat, and then with the exact time of the last message; its own heartbeat row carries the time of the sweep that vouches for every
/// connection; a new run takes that row over and gives the endpoints it left online the last sweep of the previous run as last seen;
/// reconciling makes the database agree with the connections both ways without touching a change that happened meanwhile.
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class OnlineStateTests
{
    private readonly GatewayFixture _fixture;

    public OnlineStateTests(GatewayFixture fixture)
    {
        _fixture = fixture;
    }

    private DateTime Now => _fixture.Database.Time.GetUtcNow().UtcDateTime;

    private async Task<Endpoint> ReadEndpointAsync(Guid endpointId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpointId);
    }

    private async Task<GatewayHeartbeat> ReadHeartbeatAsync()
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.GatewayHeartbeats.AsNoTracking().SingleAsync();
    }

    private async Task SetAsync(Guid endpointId, bool online, DateTime? lastSeen)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpointId).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.IsOnline, online)
            .SetProperty(e => e.LastSeenAt, lastSeen));
    }

    [Fact]
    public async Task A_new_run_takes_the_heartbeat_over_and_gives_what_it_left_online_the_last_sweep_as_last_seen()
    {
        var endpoint = await _fixture.CreateEndpointAsync();
        await SetAsync(endpoint.Id, true, Now.AddHours(-3));
        var previousSweep = Now.AddSeconds(-30);
        var previousBoot = Guid.NewGuid();
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.GatewayHeartbeats.ExecuteDeleteAsync();
            db.GatewayHeartbeats.Add(new GatewayHeartbeat
            {
                Id = GatewayHeartbeat.SingletonId, BootId = previousBoot, StartedAt = Now.AddDays(-1), SweptAt = previousSweep, Agents = 12
            });
            await db.SaveChangesAsync();
        }

        using var harness = _fixture.CreateHarness();
        await harness.Manager.ResetOnlineStateAsync(CancellationToken.None);

        var stored = await ReadEndpointAsync(endpoint.Id);
        Assert.False(stored.IsOnline);
        Assert.Equal(previousSweep, stored.LastSeenAt!.Value, TimeSpan.FromMilliseconds(1));
        var heartbeat = await ReadHeartbeatAsync();
        Assert.Equal(harness.Manager.BootId, heartbeat.BootId);
        Assert.Equal(previousBoot, heartbeat.PreviousBootId);
        Assert.Equal(previousSweep, heartbeat.PreviousSweptAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(12, heartbeat.PreviousAgents);
        Assert.Equal(Now, heartbeat.StartedAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task A_heartbeat_writes_nothing_and_the_disconnect_writes_the_time_of_the_last_message()
    {
        using var harness = _fixture.CreateHarness();
        await harness.Manager.ResetOnlineStateAsync(CancellationToken.None);
        var endpoint = await _fixture.CreateEndpointAsync();
        var opened = Now;
        using var session = await harness.OpenAsync(endpoint);

        _fixture.Database.Time.Advance(TimeSpan.FromSeconds(30));
        var lastMessage = Now;
        await harness.Manager.HandleAsync(session, new AgentMessage { Heartbeat = new Heartbeat() }, CancellationToken.None);

        var online = await ReadEndpointAsync(endpoint.Id);
        Assert.True(online.IsOnline);
        Assert.Equal(opened, online.LastSeenAt!.Value, TimeSpan.FromMilliseconds(1));

        _fixture.Database.Time.Advance(TimeSpan.FromSeconds(50));
        await harness.Manager.CloseAsync(session);

        var offline = await ReadEndpointAsync(endpoint.Id);
        Assert.False(offline.IsOnline);
        Assert.Equal(lastMessage, offline.LastSeenAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task The_heartbeat_row_carries_the_last_sweep_and_the_connections_and_only_for_its_own_run()
    {
        using var harness = _fixture.CreateHarness();
        await harness.Manager.ResetOnlineStateAsync(CancellationToken.None);
        var endpoint = await _fixture.CreateEndpointAsync();
        using var session = await harness.OpenAsync(endpoint);
        _fixture.Database.Time.Advance(TimeSpan.FromSeconds(10));
        harness.Manager.Sweep();

        using var writer = new GatewayHeartbeatWriter(harness.Manager, harness.Store, _fixture.Database.Time,
            NullLogger<GatewayHeartbeatWriter>.Instance);
        Assert.True(await writer.WriteAsync(CancellationToken.None));

        var heartbeat = await ReadHeartbeatAsync();
        Assert.Equal(Now, heartbeat.SweptAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal((1, 0), (heartbeat.Agents, heartbeat.Watchdogs));

        // A second gateway took the row over: the first one no longer vouches for its connections.
        using var newer = _fixture.CreateHarness();
        await newer.Manager.ResetOnlineStateAsync(CancellationToken.None);
        _fixture.Database.Time.Advance(TimeSpan.FromSeconds(10));
        harness.Manager.Sweep();
        Assert.False(await writer.WriteAsync(CancellationToken.None));
        Assert.Equal(newer.Manager.BootId, (await ReadHeartbeatAsync()).BootId);
    }

    [Fact]
    public async Task Reconciling_makes_the_database_agree_with_the_connections_both_ways()
    {
        using var harness = _fixture.CreateHarness();
        await harness.Manager.ResetOnlineStateAsync(CancellationToken.None);
        var connected = await _fixture.CreateEndpointAsync();
        var gone = await _fixture.CreateEndpointAsync();
        var meanwhile = await _fixture.CreateEndpointAsync();
        using var session = await harness.OpenAsync(connected);

        // The workers marked the connected agent offline while the heartbeat could not be written; a disconnect of another one was lost;
        // a third connected after the snapshot of this pass (to another run, in this test) and must stay online.
        await SetAsync(connected.Id, false, Now);
        await SetAsync(gone.Id, true, Now.AddMinutes(-2));
        await SetAsync(meanwhile.Id, true, Now.AddSeconds(1));

        Assert.True(await harness.Manager.ReconcileAsync(CancellationToken.None) >= 2);

        Assert.True((await ReadEndpointAsync(connected.Id)).IsOnline);
        Assert.False((await ReadEndpointAsync(gone.Id)).IsOnline);
        Assert.True((await ReadEndpointAsync(meanwhile.Id)).IsOnline);
        Assert.Contains(connected.Id.ToString(), _fixture.Database.Bus.PayloadsFor(Core.Interfaces.NotificationChannels.EndpointStatus));

        // Nothing left to correct.
        await SetAsync(meanwhile.Id, false, Now);
        Assert.Equal(0, await harness.Manager.ReconcileAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Shutting_down_writes_the_last_message_of_every_session()
    {
        using var harness = _fixture.CreateHarness();
        await harness.Manager.ResetOnlineStateAsync(CancellationToken.None);
        var endpoint = await _fixture.CreateEndpointAsync();
        using var session = await harness.OpenAsync(endpoint);
        _fixture.Database.Time.Advance(TimeSpan.FromSeconds(15));
        var lastMessage = Now;
        await harness.Manager.HandleAsync(session, new AgentMessage { Heartbeat = new Heartbeat() }, CancellationToken.None);
        _fixture.Database.Time.Advance(TimeSpan.FromSeconds(30));

        await harness.Manager.StopAsync(CancellationToken.None);

        var stored = await ReadEndpointAsync(endpoint.Id);
        Assert.False(stored.IsOnline);
        Assert.Equal(lastMessage, stored.LastSeenAt!.Value, TimeSpan.FromMilliseconds(1));
    }
}
