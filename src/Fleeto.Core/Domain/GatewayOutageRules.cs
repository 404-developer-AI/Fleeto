using System.Globalization;
using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>An outage as the rules judge it.</summary>
public sealed record OutageState(GatewayOutageCause Cause, DateTime StartedAt, DateTime? EndedAt, DateTime? AlertsFrom, int ConnectedBefore,
    int Endpoints, int Clients);

/// <summary>
/// Online state and last seen (0.9.0, ARCHITECTURE.md §4): the gateway writes an endpoint row only when its state changes and proves with
/// one heartbeat of its own (<see cref="GatewayHeartbeat"/>) that the endpoints it left online are still connected. When the cause of a
/// disconnection is central (the gateway stopped or restarted, or many endpoints of several clients dropped at once), the endpoints it took
/// offline get no offline alert while it lasts and for <see cref="AlertMargin"/> after; it is one problem of instance health instead.
/// </summary>
public static class GatewayOutageRules
{
    /// <summary>
    /// A heartbeat whose sweep is older than this means the gateway stopped or hangs. It sweeps and writes every 10 seconds, so a sweep is
    /// normally at most some 20 seconds old; the rest is room for a slow database.
    /// </summary>
    public static readonly TimeSpan HeartbeatStaleAfter = TimeSpan.FromSeconds(45);

    /// <summary>After an outage ended, the agents get this long to connect again (backoff with jitter) before offline alerts open.</summary>
    public static readonly TimeSpan AlertMargin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// An endpoint counts as taken offline by an outage when its offline time is at most this long before the outage began: its last
    /// message precedes its disconnection by up to a heartbeat (at most 300 seconds) and the outage is dated by its first disconnection.
    /// </summary>
    public static readonly TimeSpan MatchTolerance = TimeSpan.FromMinutes(6);

    /// <summary>A mass disconnect: at least this many endpoints within <see cref="MassDisconnectWindow"/>.</summary>
    public const int MassDisconnectMinimum = 50;

    /// <summary>A mass disconnect: at least this share of the endpoints that were connected.</summary>
    public const double MassDisconnectShare = 0.3;

    /// <summary>A mass disconnect spans at least this many clients; a single office going dark is that client's own problem.</summary>
    public const int MassDisconnectClients = 3;

    public static readonly TimeSpan MassDisconnectWindow = TimeSpan.FromMinutes(1);

    /// <summary>A mass disconnect ends once this share of the endpoints connected before it is connected again.</summary>
    public const double MassDisconnectRecovered = 0.7;

    /// <summary>
    /// A mass disconnect ends after this long however many came back: the gateway runs, so endpoints still offline then have a cause the
    /// admin must see per endpoint.
    /// </summary>
    public static readonly TimeSpan MassDisconnectMaxDuration = TimeSpan.FromMinutes(30);

    /// <summary>Outages are kept this long.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    /// <summary>
    /// SQL condition, true while an outage holds back the alert of an endpoint offline since <paramref name="offlineSince"/>: the endpoint went
    /// offline within the outage (allowing <see cref="MatchTolerance"/> before it) and its alerts may not open yet. Uses the parameter @now.
    /// </summary>
    public static string HoldsAlertSql(string offlineSince) => $"""
        EXISTS (SELECT 1 FROM "GatewayOutages" o
                WHERE {offlineSince} >= o."StartedAt" - make_interval(secs => {(int)MatchTolerance.TotalSeconds})
                  AND (o."EndedAt" IS NULL OR {offlineSince} <= o."EndedAt")
                  AND (o."AlertsFrom" IS NULL OR o."AlertsFrom" > @now))
        """;

    /// <summary>The C# twin of <see cref="HoldsAlertSql"/>, kept equal by a test.</summary>
    public static bool HoldsAlert(OutageState outage, DateTime offlineSince, DateTime now) =>
        offlineSince >= outage.StartedAt - MatchTolerance
        && (outage.EndedAt is not { } ended || offlineSince <= ended)
        && (outage.AlertsFrom is not { } from || from > now);

    /// <summary>The heartbeat says the gateway runs. One from the future was written while the clock ran ahead and says nothing.</summary>
    public static bool IsAlive(DateTime sweptAt, DateTime now) => now - sweptAt <= HeartbeatStaleAfter && !StoredTimes.IsInFuture(sweptAt, now);

    /// <summary>
    /// The last seen to show for an endpoint: for one that is online, the sweep of a live gateway heartbeat, which the gateway promises is
    /// true; otherwise what is stored, the exact last message.
    /// </summary>
    public static DateTime? LastSeen(bool online, DateTime? stored, DateTime? liveSweptAt) =>
        online && liveSweptAt is { } swept && (stored is null || swept > stored) ? swept : stored;

    /// <summary>Whether this many endpoints disconnecting within <see cref="MassDisconnectWindow"/> is a mass disconnect.</summary>
    public static bool IsMassDisconnect(int dropped, int clients, int stillOnline) =>
        dropped >= MassDisconnectMinimum && clients >= MassDisconnectClients && dropped >= MassDisconnectShare * (dropped + stillOnline);

    /// <summary>Whether a mass disconnect has ended: most are back, or it lasted too long.</summary>
    public static bool MassDisconnectEnded(OutageState outage, int online, DateTime now) =>
        online >= MassDisconnectRecovered * outage.ConnectedBefore || now - outage.StartedAt >= MassDisconnectMaxDuration;

    /// <summary>
    /// The problem of instance health while an outage lasts or holds alerts back. Branding §8: the cause and the next step. One key for every
    /// outage, so a restart right after a crash stays one problem.
    /// </summary>
    public static HealthFinding? Finding(IReadOnlyList<OutageState> outages, int online, DateTime now)
    {
        var current = outages.Where(o => o.EndedAt is null || o.AlertsFrom > now).OrderByDescending(o => o.StartedAt).FirstOrDefault();
        if (current is null)
        {
            return null;
        }

        var back = $"{online.ToString("N0", CultureInfo.InvariantCulture)} of {Math.Max(online, current.ConnectedBefore).ToString("N0", CultureInfo.InvariantCulture)} agents are connected again.";
        var wait = current.AlertsFrom is { } from
            ? $"Offline alerts of the endpoints it disconnected wait until {Time(from)} UTC; endpoints still offline then get their alert."
            : "Offline alerts of the endpoints it disconnected wait until it is over.";
        return current switch
        {
            { Cause: GatewayOutageCause.GatewayStopped, EndedAt: null } => new HealthFinding("gateway.outage", HealthComponent.Gateway, AlertSeverity.Critical,
                $"The gateway has not reported since {Time(current.StartedAt)} UTC, so every agent is shown offline.",
                $"Agents cannot connect until it runs again. Check the fleeto-gateway container on the VPS with 'docker compose ps' and its log. {wait}"),
            { Cause: GatewayOutageCause.GatewayStopped or GatewayOutageCause.GatewayRestarted } => new HealthFinding("gateway.outage", HealthComponent.Gateway,
                AlertSeverity.Warning,
                $"The gateway was unavailable from {Time(current.StartedAt)} to {Time(current.EndedAt!.Value)} UTC. {back}",
                $"{wait} If it happens again without an update, check the log of the fleeto-gateway container."),
            { EndedAt: null } => new HealthFinding("gateway.outage", HealthComponent.Gateway, AlertSeverity.Critical,
                $"{current.Endpoints.ToString("N0", CultureInfo.InvariantCulture)} endpoints of {current.Clients} clients disconnected within a minute at {Time(current.StartedAt)} UTC.",
                $"The gateway runs, so the cause lies between the agents and the VPS: the host proxy, the network of the VPS or its provider. {back} {wait} " +
                $"This lasts at most {(int)MassDisconnectMaxDuration.TotalMinutes} minutes."),
            _ => new HealthFinding("gateway.outage", HealthComponent.Gateway, AlertSeverity.Warning,
                $"{current.Endpoints.ToString("N0", CultureInfo.InvariantCulture)} endpoints of {current.Clients} clients disconnected at {Time(current.StartedAt)} UTC. {back}",
                $"{wait} If it happens again, check the host proxy and the network of the VPS.")
        };
    }

    private static string Time(DateTime value) => value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
