using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Stores what the patch management product reports about one endpoint (0.4.0 step 2), shared by the sync of every
/// organization (<see cref="PatchSyncService"/>) and the sync of one endpoint a technician asks for (0.6.0,
/// <see cref="PatchRequestService"/>), so both store, alert and forget the same way. The caller saves.
/// </summary>
internal static class PatchStateWriter
{
    /// <summary>After this long without contact, the product's patch state is too old to mean anything.</summary>
    public static readonly TimeSpan StaleAfter = PatchStateRules.StaleAfter;

    /// <summary>The target of the alert about an endpoint that reports the Action1 agent of another one.</summary>
    public const string ClaimTarget = "claim";

    public const string GoneReason = "The endpoint is no longer in patch management.";

    public const string UnmappedReason = "Action1 no longer reports to Fleeto for the client of this endpoint.";

    /// <summary>
    /// Copies what the product reported onto the state of the endpoint, creating the state when it has none. What Action1 left out, or Fleeto
    /// could not read, keeps the value it had and is named in <see cref="EndpointPatchState.ScanProblem"/>, with since when in
    /// <see cref="EndpointPatchState.ScanFailingSince"/>: such a state is not current (<see cref="PatchStateRules"/>).
    /// </summary>
    public static EndpointPatchState Store(FleetoDbContext db, EndpointPatchState? state, Endpoint endpoint, Action1Endpoint item, string tenantId,
        DateTime now)
    {
        if (state is null)
        {
            state = new EndpointPatchState { EndpointId = endpoint.Id, ClientId = endpoint.ClientId };
            db.EndpointPatchStates.Add(state);
        }

        // An endpoint the Fleeto agent scanned until its Action1 agent appeared is Action1's from now on (0.9.0); the next detail read
        // replaces the missing updates of the scan.
        if (state.Engine != PatchEngine.Action1 || !string.Equals(state.ExternalEndpointId, item.Id, StringComparison.OrdinalIgnoreCase))
        {
            // Nothing of a scan, or of another endpoint in Action1, stands in for what is unknown now.
            state.Coverage = PatchCoverage.Active;
            state.ProductLastSeenAt = null;
            state.ScanFailingSince = null;
            state.DetailAttemptedAt = null;
        }

        var unknown = new List<string>();
        if (item.Coverage is null)
        {
            unknown.Add("whether it patches this endpoint");
        }

        if (!PatchStateRules.IsKnownContact(item.LastSeenAt, now))
        {
            unknown.Add("when it last saw this endpoint");
        }

        if (!item.CountsKnown)
        {
            unknown.Add("how many updates this endpoint misses");
        }

        state.Engine = PatchEngine.Action1;
        state.ScanTool = string.Empty;
        state.ScanProblem = unknown.Count == 0 ? null : $"Fleeto could not read from Action1 {string.Join(" and ", unknown)}.";
        state.ScanFailingSince = unknown.Count == 0 ? null : state.ScanFailingSince ?? now;
        state.ScanSource = string.Empty;
        state.ScanSourceServer = string.Empty;
        state.ExternalEndpointId = item.Id;
        state.ExternalTenantId = tenantId;
        state.Coverage = item.Coverage ?? state.Coverage;
        if (item is { MissingCritical: { } critical, MissingOther: { } other })
        {
            (state.MissingCritical, state.MissingOther) = (critical, other);
        }

        state.RebootRequired = item.RebootRequired;
        state.ProductLastSeenAt = PatchStateRules.IsKnownContact(item.LastSeenAt, now) ? item.LastSeenAt : state.ProductLastSeenAt;
        state.ProductAgentVersion = Cut(item.AgentVersion, 50);
        state.UpdatedAt = now;
        return state;
    }

    /// <summary>
    /// The missing updates of one endpoint as the product lists them now; null when they could not be read completely, in which case the stored
    /// ones stay.
    /// </summary>
    public static async Task<IReadOnlyList<Action1MissingUpdate>?> ReadDetailAsync(Action1Client client, string tenantId, Guid endpointId,
        string externalEndpointId, ILogger logger, CancellationToken cancellationToken)
    {
        var updates = await client.ListMissingUpdatesAsync(tenantId, externalEndpointId, cancellationToken);
        if (updates is { Ok: true, Partial: false, Value: { } list })
        {
            return list;
        }

        logger.LogInformation("The missing updates of endpoint {EndpointId} could not be read: {Message}", endpointId,
            updates.Ok ? "Action1 listed an update Fleeto could not read." : updates.Message);
        return null;
    }

    /// <summary>The counts of missing updates, taken from the list itself: Action1 may leave them out of an endpoint.</summary>
    public static Action1Endpoint WithCounts(Action1Endpoint item, IReadOnlyList<Action1MissingUpdate> updates)
    {
        var critical = updates.Count(u => u.Severity == PatchSeverity.Critical);
        return item with { MissingCritical = critical, MissingOther = updates.Count - critical };
    }

    /// <summary>Replaces the missing updates of the endpoint with what the product lists now.</summary>
    public static async Task StoreDetailAsync(FleetoDbContext db, Endpoint endpoint, IReadOnlyList<Action1MissingUpdate> updates, DateTime now,
        CancellationToken cancellationToken)
    {
        await ClearDetailAsync(db, endpoint.Id, cancellationToken);
        foreach (var update in updates)
        {
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(),
                EndpointId = endpoint.Id,
                ClientId = endpoint.ClientId,
                ExternalUpdateId = Cut(update.Id, 200),
                Name = Cut(update.Name, 300),
                Vendor = Cut(update.Vendor, 200),
                Version = Cut(update.Version, 100),
                KbNumber = Cut(update.KbNumber, 20),
                Severity = update.Severity,
                InstalledVersion = Cut(update.InstalledVersion, 100),
                ReleaseDate = update.ReleaseDate,
                UpdateType = Cut(update.UpdateType, 50),
                ApprovalStatus = Cut(update.ApprovalStatus, 20),
                Cves = [.. update.Cves.Take(200)],
                UpdatedAt = now
            });
        }
    }

    /// <summary>
    /// Saves what the context holds with the notifications of its alerts, completely or not at all. The alerts are saved first: the
    /// notifications are composed from the stored alerts, so one that is not saved yet reaches nobody. Joins the transaction of the caller.
    /// </summary>
    public static async Task SaveWithNotificationsAsync(FleetoDbContext db, AlertNotificationService notifier,
        IReadOnlyCollection<AlertTransition> transitions, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.SaveChangesAsync(cancellationToken);
        if (transitions.Count > 0)
        {
            await notifier.AddNotificationsAsync(db, transitions, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// True when a failure belongs to the one organization, endpoint or request it happened for, so the others go on: a value that cannot be
    /// stored, a row that changed or went at the same moment, or a defect. False when the workers stop or the database cannot be reached.
    /// </summary>
    public static bool IsFailureOfOne(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            // Integrity constraint violations, and a transaction PostgreSQL rolled back because of another one.
            if (ex is PostgresException { SqlState: ['2', '3', ..] or ['4', '0', ..] })
            {
                return true;
            }
        }

        return IsolatedWork.IsFaultOfItem(exception);
    }

    public static async Task ClearDetailAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken) =>
        db.EndpointMissingUpdates.RemoveRange(await db.EndpointMissingUpdates.Where(u => u.EndpointId == endpointId).ToListAsync(cancellationToken));

    /// <summary>
    /// Opens or resolves the alert about the patch state itself: the product does not patch this endpoint, has not seen it for too long, or
    /// leaves out for more than <see cref="PatchStateRules.UnknownAfter"/> how it is doing. An open alert resolves only when everything is
    /// known and good. Missing updates are not an alert; they are the state the UI shows.
    /// </summary>
    public static async Task AlertAsync(FleetoDbContext db, Endpoint endpoint, EndpointPatchState state, bool inMaintenance,
        List<AlertTransition> transitions, DateTime now, CancellationToken cancellationToken)
    {
        var (target, problem) = state.Coverage == PatchCoverage.Inactive
            ? ("coverage", $"{endpoint.Hostname} is not patched by Action1 any more. Check the Action1 subscription: endpoints above the licensed number become inactive.")
            : state.ScanFailingSince is { } since && now - since > PatchStateRules.UnknownAfter
                ? ("unknown", $"The patch state of {endpoint.Hostname} is unknown since {since:yyyy-MM-dd}. {state.ScanProblem} Check this endpoint in the Action1 console.")
            : state.ScanFailingSince is null && state.ProductLastSeenAt is { } seen && now - seen > StaleAfter
                ? ("stale", $"Action1 has not seen {endpoint.Hostname} since {seen:yyyy-MM-dd}. Its patch state is too old to rely on; check the Action1 agent on the endpoint.")
                : (string.Empty, (string?)null);

        var open = await db.Alerts.FirstOrDefaultAsync(
            a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState && a.Target != ClaimTarget && a.State != AlertState.Resolved,
            cancellationToken);

        if (problem is null)
        {
            if (open is not null && state.ScanFailingSince is null)
            {
                Resolve(open, "Action1 patches this endpoint again.", transitions, now);
            }

            return;
        }

        if (open is not null || inMaintenance)
        {
            // An endpoint in maintenance opens no alerts (CLAUDE.md, Maintenance mode); the state is stored either way.
            return;
        }

        var alert = new Alert
        {
            Id = Guid.NewGuid(),
            ClientId = endpoint.ClientId,
            EndpointId = endpoint.Id,
            Kind = AlertKind.PatchState,
            Target = target,
            Severity = AlertSeverity.Warning,
            State = AlertState.Open,
            Title = Cut(problem, 500),
            Detail = Cut($"Missing updates{(state.ScanFailingSince is null ? "" : " when Fleeto last read them")}: {state.MissingCritical} critical, {state.MissingOther} other.", 2000),
            OpenedAt = now,
            UpdatedAt = now
        };
        db.Alerts.Add(alert);
        transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Opened));
    }

    /// <summary>
    /// Opens an alert on every endpoint of the client that reports the Action1 agent of another endpoint while both are online, and resolves
    /// the alerts of the ones that no longer do.
    /// </summary>
    public static async Task ClaimAlertsAsync(FleetoDbContext db, Guid clientId, IReadOnlyCollection<(Endpoint Endpoint, Endpoint Holder)> claims,
        IReadOnlySet<Guid> inMaintenance, List<AlertTransition> transitions, DateTime now, CancellationToken cancellationToken)
    {
        var open = await db.Alerts
            .Where(a => a.ClientId == clientId && a.Kind == AlertKind.PatchState && a.Target == ClaimTarget && a.State != AlertState.Resolved)
            .ToListAsync(cancellationToken);
        var claimants = claims.Select(c => c.Endpoint.Id).ToHashSet();
        foreach (var alert in open.Where(a => !claimants.Contains(a.EndpointId)))
        {
            Resolve(alert, "The endpoint no longer reports the Action1 agent of another endpoint that is online.", transitions, now);
        }

        var alerted = open.Select(a => a.EndpointId).ToHashSet();
        foreach (var (endpoint, holder) in claims.Where(c => !alerted.Contains(c.Endpoint.Id) && !inMaintenance.Contains(c.Endpoint.Id)))
        {
            var alert = new Alert
            {
                Id = Guid.NewGuid(),
                ClientId = endpoint.ClientId,
                EndpointId = endpoint.Id,
                Kind = AlertKind.PatchState,
                Target = ClaimTarget,
                Severity = AlertSeverity.Warning,
                State = AlertState.Open,
                Title = Cut($"{Cut(endpoint.Hostname, 200)} reports the same Action1 agent as {Cut(holder.Hostname, 200)}.", 500),
                Detail = Cut($"Both endpoints are online, so {Cut(holder.Hostname, 200)} keeps its patch state and {Cut(endpoint.Hostname, 200)} has none. " +
                             "Check which machine runs this Action1 agent. After cloning a machine, install the Action1 agent on the clone again.", 2000),
                OpenedAt = now,
                UpdatedAt = now
            };
            db.Alerts.Add(alert);
            transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Opened));
        }
    }

    /// <summary>
    /// An endpoint the product no longer reports loses its state and its missing updates, and its patch state alert
    /// resolves: saying nothing is better than showing a state that was true a week ago.
    /// </summary>
    public static async Task ForgetAsync(FleetoDbContext db, EndpointPatchState gone, List<AlertTransition> transitions, DateTime now, string reason,
        CancellationToken cancellationToken)
    {
        db.EndpointPatchStates.Remove(gone);
        await ClearDetailAsync(db, gone.EndpointId, cancellationToken);
        var open = await db.Alerts.FirstOrDefaultAsync(
            a => a.EndpointId == gone.EndpointId && a.Kind == AlertKind.PatchState && a.Target != ClaimTarget && a.State != AlertState.Resolved,
            cancellationToken);
        if (open is not null)
        {
            Resolve(open, reason, transitions, now);
        }
    }

    /// <summary>
    /// Forgets every patch state of Action1 whose organization is not the one its client is mapped to now, or whose client has none: the
    /// mapping was changed or removed, the integration was removed, or the endpoint moved to another client. Nobody reads that organization
    /// for the client any more, so the state would never change again, count as compliant and keep the endpoint out of patching by Fleeto.
    /// Also when the integration is switched off, where the states of mapped clients stay.
    /// </summary>
    public static async Task ForgetUnmappedAsync(IFleetoDbContextFactory factory, INotificationBus bus, AlertNotificationService notifier,
        ILogger logger, DateTime now, CancellationToken cancellationToken)
    {
        List<Guid> clientIds;
        await using (var db = factory.CreateSystem())
        {
            var unmapped = await Unmapped(db).Select(s => s.ClientId).Distinct().ToListAsync(cancellationToken);
            var claims = await UnmappedClaims(db).Select(a => a.ClientId).Distinct().ToListAsync(cancellationToken);
            clientIds = [.. unmapped.Union(claims)];
        }

        foreach (var clientId in clientIds)
        {
            try
            {
                await using var db = factory.CreateSystem();
                var transitions = new List<AlertTransition>();
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var states = await Unmapped(db).Where(s => s.ClientId == clientId).ToListAsync(cancellationToken);
                foreach (var state in states)
                {
                    await ForgetAsync(db, state, transitions, now, UnmappedReason, cancellationToken);
                    // Fleeto may patch the endpoint from now on: its configuration is signed again.
                    db.ConfigChangeEvents.Add(new ConfigChangeEvent { Scope = ConfigChangeScope.Endpoint, ScopeId = state.EndpointId, CreatedAt = now });
                }

                foreach (var alert in await UnmappedClaims(db).Where(a => a.ClientId == clientId).ToListAsync(cancellationToken))
                {
                    Resolve(alert, UnmappedReason, transitions, now);
                }

                var ids = states.Select(s => s.EndpointId).ToList();
                transitions.AddRange(await MissingUpdateChecks.ForgetAsync(db, ids, now, cancellationToken));
                await db.SaveChangesAsync(cancellationToken);
                var (_, scheduled) = await ScheduledPatchingChecks.EvaluateAsync(db, ids, now, cancellationToken);
                transitions.AddRange(scheduled);
                await SaveWithNotificationsAsync(db, notifier, transitions, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                await AlertCleanup.PublishAsync(bus, transitions.Select(t => t.AlertId), cancellationToken);
                logger.LogInformation("Forgot the Action1 patch state of {Count} endpoints of client {ClientId}: its organization is no longer mapped",
                    states.Count, clientId);
            }
            catch (Exception ex) when (IsFailureOfOne(ex))
            {
                logger.LogError(ex, "The Action1 patch state of client {ClientId} could not be forgotten; tried again in the next pass", clientId);
            }
        }
    }

    private static IQueryable<EndpointPatchState> Unmapped(FleetoDbContext db) =>
        db.EndpointPatchStates.Where(s => s.Engine == PatchEngine.Action1 &&
                                          !db.IntegrationMappings.Any(m => m.ClientId == s.ClientId && m.ExternalTenantId == s.ExternalTenantId));

    private static IQueryable<Alert> UnmappedClaims(FleetoDbContext db) =>
        db.Alerts.Where(a => a.Kind == AlertKind.PatchState && a.Target == ClaimTarget && a.State != AlertState.Resolved &&
                             !db.IntegrationMappings.Any(m => m.ClientId == a.ClientId));

    /// <summary>The endpoints of the client that are in maintenance right now, by any of the four ways maintenance applies.</summary>
    public static async Task<HashSet<Guid>> InMaintenanceAsync(FleetoDbContext db, Guid clientId, DateTime now,
        CancellationToken cancellationToken) =>
        [.. await db.Endpoints
            .Where(e => e.ClientId == clientId)
            .Where(MaintenanceRules.EndpointInMaintenance(now, db.MaintenanceWindowOccurrences, EffectivePolicies.Query(db)))
            .Select(e => e.Id)
            .ToListAsync(cancellationToken)];

    private static void Resolve(Alert alert, string reason, List<AlertTransition> transitions, DateTime now)
    {
        alert.State = AlertState.Resolved;
        alert.ResolvedAt = now;
        alert.ResolvedReason = reason;
        alert.UpdatedAt = now;
        transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Resolved));
    }

    private static string Cut(string value, int max) => SafeText.Cut(value, max);
}
