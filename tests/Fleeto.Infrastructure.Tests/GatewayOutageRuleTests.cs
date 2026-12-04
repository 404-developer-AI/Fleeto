using Fleeto.Core.Domain;
using Fleeto.Core.Entities;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Online state and last seen (0.9.0, ARCHITECTURE.md §4): when the heartbeat of the gateway counts as alive, which last seen UI and API show,
/// when many disconnects at once are a mass disconnect and when it ends, which offline alerts an outage holds back, and the problem of
/// instance health it opens.
/// </summary>
public sealed class GatewayOutageRuleTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 14, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void The_gateway_is_alive_while_its_last_sweep_is_at_most_45_seconds_old()
    {
        Assert.True(GatewayOutageRules.IsAlive(Now.AddSeconds(-20), Now));
        Assert.True(GatewayOutageRules.IsAlive(Now.AddSeconds(-45), Now));
        Assert.False(GatewayOutageRules.IsAlive(Now.AddSeconds(-46), Now));
    }

    [Fact]
    public void An_online_endpoint_is_last_seen_at_the_live_sweep_and_an_offline_one_at_its_last_message()
    {
        var connected = Now.AddHours(-3);
        var sweep = Now.AddSeconds(-8);

        Assert.Equal(sweep, GatewayOutageRules.LastSeen(true, connected, sweep));
        Assert.Equal(sweep, GatewayOutageRules.LastSeen(true, null, sweep));
        // Without a live heartbeat nobody vouches for the connection: what is stored.
        Assert.Equal(connected, GatewayOutageRules.LastSeen(true, connected, null));
        Assert.Equal(connected, GatewayOutageRules.LastSeen(false, connected, sweep));
        // Never earlier than what is stored.
        Assert.Equal(Now, GatewayOutageRules.LastSeen(true, Now, sweep));
    }

    [Theory]
    [InlineData(50, 3, 100, true)]
    [InlineData(49, 3, 10, false)]   // too few
    [InlineData(500, 2, 100, false)] // one or two clients: their own problem
    [InlineData(50, 3, 117, false)]  // under 30% of what was connected
    [InlineData(60, 5, 140, true)]
    public void A_mass_disconnect_needs_50_endpoints_of_3_clients_and_30_percent(int dropped, int clients, int online, bool expected) =>
        Assert.Equal(expected, GatewayOutageRules.IsMassDisconnect(dropped, clients, online));

    [Fact]
    public void A_mass_disconnect_ends_when_70_percent_are_back_or_after_30_minutes()
    {
        var outage = new OutageState(GatewayOutageCause.MassDisconnect, Now.AddMinutes(-5), null, null, 1000, 400, 6);

        Assert.False(GatewayOutageRules.MassDisconnectEnded(outage, 699, Now));
        Assert.True(GatewayOutageRules.MassDisconnectEnded(outage, 700, Now));
        Assert.True(GatewayOutageRules.MassDisconnectEnded(outage with { StartedAt = Now.AddMinutes(-30) }, 0, Now));
    }

    [Fact]
    public void An_outage_holds_back_the_alerts_of_what_it_disconnected_until_its_margin_has_passed()
    {
        var started = Now.AddMinutes(-20);
        var open = new OutageState(GatewayOutageCause.GatewayStopped, started, null, null, 100, 0, 0);

        Assert.True(GatewayOutageRules.HoldsAlert(open, started, Now));
        // The last message precedes the disconnection by up to a heartbeat.
        Assert.True(GatewayOutageRules.HoldsAlert(open, started.AddMinutes(-5), Now));
        // An endpoint that went offline well before is its own problem.
        Assert.False(GatewayOutageRules.HoldsAlert(open, started.AddMinutes(-7), Now));

        var ended = open with { EndedAt = Now.AddMinutes(-2), AlertsFrom = Now.AddMinutes(3) };
        Assert.True(GatewayOutageRules.HoldsAlert(ended, started.AddMinutes(1), Now));
        // Dropped after the outage ended: not held.
        Assert.False(GatewayOutageRules.HoldsAlert(ended, Now.AddMinutes(-1), Now));
        // The margin passed: the alert opens.
        Assert.False(GatewayOutageRules.HoldsAlert(ended, started.AddMinutes(1), Now.AddMinutes(3)));
    }

    [Fact]
    public void A_stopped_gateway_is_one_critical_problem_that_states_the_cause_and_the_next_step()
    {
        var finding = GatewayOutageRules.Finding([new OutageState(GatewayOutageCause.GatewayStopped, Now.AddMinutes(-3), null, null, 200, 0, 0)], 0, Now);

        Assert.NotNull(finding);
        Assert.Equal(("gateway.outage", HealthComponent.Gateway, AlertSeverity.Critical), (finding.Key, finding.Component, finding.Severity));
        Assert.Equal("The gateway has not reported since 2026-12-04 13:57 UTC, so every agent is shown offline.", finding.Title);
        Assert.Contains("docker compose ps", finding.Detail);
        Assert.DoesNotContain("!", finding.Title + finding.Detail);
    }

    [Fact]
    public void A_restart_is_a_warning_with_the_agents_back_until_its_margin_passed()
    {
        var restart = new OutageState(GatewayOutageCause.GatewayRestarted, Now.AddMinutes(-2), Now.AddMinutes(-1), Now.AddMinutes(4), 1000, 0, 0);

        var finding = GatewayOutageRules.Finding([restart], 812, Now);

        Assert.NotNull(finding);
        Assert.Equal(AlertSeverity.Warning, finding.Severity);
        Assert.Equal("The gateway was unavailable from 2026-12-04 13:58 to 2026-12-04 13:59 UTC. 812 of 1,000 agents are connected again.", finding.Title);
        Assert.StartsWith("Offline alerts of the endpoints it disconnected wait until 2026-12-04 14:04 UTC", finding.Detail);
        Assert.Null(GatewayOutageRules.Finding([restart], 1000, Now.AddMinutes(4)));
    }

    [Fact]
    public void A_mass_disconnect_names_its_size_and_where_to_look()
    {
        var finding = GatewayOutageRules.Finding([new OutageState(GatewayOutageCause.MassDisconnect, Now.AddMinutes(-1), null, null, 1000, 600, 7)], 400, Now);

        Assert.NotNull(finding);
        Assert.Equal(AlertSeverity.Critical, finding.Severity);
        Assert.Equal("600 endpoints of 7 clients disconnected within a minute at 2026-12-04 13:59 UTC.", finding.Title);
        Assert.Contains("the host proxy", finding.Detail);
    }
}
