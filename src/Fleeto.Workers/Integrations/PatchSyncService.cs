using Fleeto.Infrastructure.Services;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Reads the patch state of every managed endpoint from the patch management product (0.4.0 step 2).
///
/// One pass per organization every <see cref="SyncInterval"/>: the counts of missing updates come from one listing, the
/// detail only for endpoints that miss something, because Action1 counts every call against one budget for the whole
/// enterprise. Endpoints are matched on the id the Fleeto agent reads from the Action1 agent on the endpoint itself, and
/// only within the client the organization is mapped to, so patch state can never appear under another client.
/// <para>
/// What Fleeto stores is the current state, not a history: the product keeps that. An endpoint the product no longer
/// knows loses its state rather than keeping a stale one, and an endpoint the product does not patch (over its quota, or
/// not seen for too long) opens an alert instead of looking compliant.
/// </para>
/// <para>
/// Every organization is stored on its own, completely or not at all, and so is the detail of every endpoint: what goes wrong with one
/// never undoes or holds up the others. The outcome per organization is kept on its mapping (<see cref="IntegrationMapping.PatchReadError"/>).
/// </para>
/// </summary>
public sealed class PatchSyncService : WorkerLoop
{
    /// <summary>How often the patch state of every organization is read.</summary>
    public static readonly TimeSpan SyncInterval = TimeSpan.FromHours(4);

    /// <summary>After this long without contact, the product's patch state is too old to mean anything.</summary>
    public static readonly TimeSpan StaleAfter = PatchStateWriter.StaleAfter;

    /// <summary>
    /// Endpoints whose missing updates are read in detail in one pass. The counts of every endpoint are always current;
    /// detail beyond this many endpoints waits for the next pass. The clients take turns, and within a client the endpoint that waits
    /// longest goes first, so neither a large client nor the same endpoints can spend the whole budget.
    /// </summary>
    public const int MaxDetailPerPass = 200;

    /// <summary>After this many lists of missing updates in a row that could not be read, the rest waits for the next pass.</summary>
    internal const int MaxDetailFailures = 5;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly Action1ClientFactory _clients;
    private readonly AlertNotificationService _notifier;
    private readonly LicenseService _licenses;
    private readonly CircuitBreaker _breaker;

    public PatchSyncService(IFleetoDbContextFactory dbFactory, INotificationBus bus, Action1ClientFactory clients,
        AlertNotificationService notifier, LicenseService licenses, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<PatchSyncService> logger)
        : base("patch-sync", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _clients = clients;
        _notifier = notifier;
        _licenses = licenses;
        _breaker = new CircuitBreaker(failureThreshold: 3, pause: TimeSpan.FromMinutes(15), time);
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(5);

    /// <summary>10,000 endpoints are 200 pages, and 200 lists of missing updates come on top, at 20 requests a minute for the whole instance.</summary>
    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(60);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await SyncAsync(force: false, cancellationToken);
        return false;
    }

    /// <summary>
    /// Reads the patch state of every mapped organization whose turn it is. <paramref name="force"/> ignores both the
    /// interval and the circuit breaker, which is what a test in Settings does.
    /// </summary>
    public async Task SyncAsync(bool force, CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;

        // Also without an integration, without mappings and while it is switched off: a state nobody reads any more never changes by itself.
        await PatchStateWriter.ForgetUnmappedAsync(_dbFactory, _bus, _notifier, Logger, now, cancellationToken);

        Integration? integration;
        LicenseStatus license;
        await using (var db = _dbFactory.CreateSystem())
        {
            integration = await db.Integrations.AsNoTracking().Include(i => i.Mappings)
                .SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
            if (integration is null || !integration.Enabled || integration.Mappings.Count == 0)
            {
                return;
            }

            // Patching is a managed feature: an endpoint that is agent-only, and every endpoint once the license has run out
            // of its grace period, keeps no patch alerts (CLAUDE.md, Licensing).
            license = await _licenses.GetStatusAsync(cancellationToken);
            var released = await AlertCleanup.ResolveNotManagedAsync(db, AlertKind.PatchState, license, now, cancellationToken);
            if (released.Count > 0)
            {
                await PatchStateWriter.SaveWithNotificationsAsync(db, _notifier,
                    [.. released.Select(id => new AlertTransition(id, NotificationEvent.Resolved))], cancellationToken);
                await AlertCleanup.PublishAsync(_bus, released, cancellationToken);
            }
        }

        if (!license.AllowsManaged)
        {
            // Nothing is read while the instance has no managed tier: the state would only say what nobody may act on.
            return;
        }

        if (!force)
        {
            if (_breaker.IsOpen)
            {
                return;
            }

            if (integration.PatchSyncedAt is { } last && now - last < SyncInterval)
            {
                return;
            }
        }

        // The organization that waits longest first, so a pass that is cut short never leaves out the same ones.
        var mappings = integration.Mappings.OrderBy(m => m.PatchReadAt ?? DateTime.MinValue).ThenBy(m => m.CreatedAt).ThenBy(m => m.Id).ToList();
        var failures = new List<string>();
        using var client = _clients.TryCreate(integration);
        if (client is null)
        {
            const string unreadable = "The stored credentials could not be read. Enter the client id and client secret again.";
            foreach (var mapping in mappings)
            {
                await RecordAsync(mapping, unreadable, now, cancellationToken);
            }

            await FinishAsync(integration.Id, unreadable, now, cancellationToken);
            return;
        }

        var organizations = new List<OrganizationRead>();
        foreach (var mapping in mappings)
        {
            var (read, problem) = await ReadOrganizationAsync(client, mapping, now, cancellationToken);
            if (read is not null)
            {
                organizations.Add(read);
            }

            if (problem is not null)
            {
                failures.Add(problem);
            }

            await RecordAsync(mapping, problem, now, cancellationToken);
        }

        if (integration.FollowClients)
        {
            await IsolateAsync("The moves of Action1 endpoints between clients could not be queued", async () =>
            {
                await using var db = _dbFactory.CreateSystem();
                await QueueMovesAsync(db, integration, organizations.ToDictionary(o => o.TenantId, o => o.Reported, StringComparer.Ordinal), now,
                    cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            });
        }

        // Before the detail, so a pass that is cut short there does not read every organization again.
        await FinishAsync(integration.Id, failures.LastOrDefault(), now, cancellationToken);

        var stored = organizations.Where(o => o.Stored).ToList();
        await WriteCheckResultsAsync([.. stored.SelectMany(o => o.UpToDate)],
            [.. stored.SelectMany(o => o.Seen.Concat(o.Gone)).Distinct()], now, cancellationToken);
        var detailed = await ReadDetailsAsync(client, stored, now, cancellationToken);
        await WriteCheckResultsAsync(detailed, [], now, cancellationToken);
    }

    /// <summary>What one pass read from one organization, and what it stored of it.</summary>
    private sealed class OrganizationRead(string tenantId, IReadOnlyList<Action1Endpoint> reported)
    {
        public string TenantId { get; } = tenantId;
        public IReadOnlyList<Action1Endpoint> Reported { get; } = reported;
        public bool Stored { get; set; }

        /// <summary>Endpoints whose state was stored, the ones that miss nothing for certain, and the ones that lost their state.</summary>
        public List<Guid> Seen { get; } = [];
        public List<Guid> UpToDate { get; } = [];
        public List<Guid> Gone { get; } = [];

        /// <summary>Endpoints that miss something, or that may, in the order their missing updates are read.</summary>
        public List<DetailWanted> Wanted { get; set; } = [];
    }

    private sealed record DetailWanted(Guid EndpointId, Action1Endpoint Item, DateTime? AttemptedAt);

    /// <summary>Lists one organization and stores it in a transaction of its own. The problem is null when both worked.</summary>
    private async Task<(OrganizationRead? Read, string? Problem)> ReadOrganizationAsync(Action1Client client, IntegrationMapping mapping, DateTime now,
        CancellationToken cancellationToken)
    {
        var result = await client.ListEndpointsAsync(mapping.ExternalTenantId, cancellationToken);
        if (!result.Ok)
        {
            Logger.LogWarning("Reading the endpoints of organization {Tenant} failed: {Message}", mapping.ExternalTenantId, result.Message);
            return (null, result.Message);
        }

        var reported = result.Value ?? [];
        for (var attempt = 1; ; attempt++)
        {
            var read = new OrganizationRead(mapping.ExternalTenantId, reported);
            try
            {
                var transitions = new List<AlertTransition>();
                await using var db = _dbFactory.CreateSystem();
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await StoreOrganizationAsync(db, mapping, read, complete: !result.Partial, transitions, now, cancellationToken);
                transitions.AddRange(await MissingUpdateChecks.ForgetAsync(db, read.Gone, now, cancellationToken));
                await PatchStateWriter.SaveWithNotificationsAsync(db, _notifier, transitions, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                read.Stored = true;
                await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId), cancellationToken);
                return (read, null);
            }
            catch (Exception ex) when (PatchStateWriter.IsFailureOfOne(ex))
            {
                if (read.Stored)
                {
                    // Committed; only waking up the pages went wrong.
                    Logger.LogWarning(ex, "The alerts of organization {Tenant} were stored but not announced", mapping.ExternalTenantId);
                    return (read, null);
                }

                if (attempt == 1)
                {
                    // An endpoint that moved or was deleted at the same moment: what is stored now decides.
                    continue;
                }

                Logger.LogError(ex, "The patch state of organization {Tenant} could not be stored", mapping.ExternalTenantId);
                return (new OrganizationRead(mapping.ExternalTenantId, reported),
                    $"Fleeto could not store the patch state of organization {mapping.ExternalTenantName}. It tries again; the log of the workers has the cause.");
            }
        }
    }

    /// <summary>Keeps the outcome of an organization on its mapping, apart from the status of the connection, which another read may set to good.</summary>
    private async Task RecordAsync(IntegrationMapping mapping, string? problem, DateTime now, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var error = problem is null ? null : Cut(problem, 1000);
        // Of the organization that was read: the mapping may name another one by now.
        var rows = db.IntegrationMappings.Where(m => m.Id == mapping.Id && m.ExternalTenantId == mapping.ExternalTenantId);
        if (error is null)
        {
            await rows.ExecuteUpdateAsync(m => m.SetProperty(x => x.PatchReadAt, now).SetProperty(x => x.PatchReadError, (string?)null)
                .SetProperty(x => x.PatchReadFailingSince, (DateTime?)null), cancellationToken);
        }
        else
        {
            await rows.ExecuteUpdateAsync(m => m.SetProperty(x => x.PatchReadError, error)
                .SetProperty(x => x.PatchReadFailingSince, x => x.PatchReadFailingSince ?? now), cancellationToken);
        }
    }

    private async Task FinishAsync(Guid integrationId, string? problem, DateTime now, CancellationToken cancellationToken)
    {
        if (problem is null)
        {
            _breaker.RecordSuccess();
        }
        else if (_breaker.RecordFailure())
        {
            Logger.LogWarning("Patch sync keeps failing; pausing until {OpenUntil}", _breaker.OpenUntil);
        }

        await using var db = _dbFactory.CreateSystem();
        if (await db.Integrations.SingleOrDefaultAsync(i => i.Id == integrationId, cancellationToken) is not { } integration)
        {
            return;
        }

        integration.PatchSyncedAt = now;
        integration.LastAttemptAt = now;
        integration.Status = problem is null ? IntegrationStatus.Ok : IntegrationStatus.Failing;
        integration.StatusMessage = problem is null ? null : Cut(problem, 1000);
        if (problem is null)
        {
            integration.LastSuccessAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        await _bus.PublishAsync(NotificationChannels.Integrations, IntegrationType.Action1.ToString(), cancellationToken);
    }

    /// <summary>
    /// Reads the missing updates of the endpoints that miss something, at most <see cref="MaxDetailPerPass"/>: one of every client in turn, and
    /// within a client the endpoint that was never read or waits longest, critical ones first. Returns the endpoints whose list is new.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> ReadDetailsAsync(Action1Client client, IReadOnlyList<OrganizationRead> organizations, DateTime now,
        CancellationToken cancellationToken)
    {
        var turns = organizations
            .SelectMany(o => o.Wanted.Select((w, turn) => (Organization: o, Wanted: w, Turn: turn)))
            .OrderBy(x => x.Turn)
            .ToList();
        var read = new List<Guid>();
        var failedInARow = 0;
        var asked = 0;
        foreach (var (organization, wanted, _) in turns.Take(MaxDetailPerPass))
        {
            if (failedInARow >= MaxDetailFailures)
            {
                Logger.LogWarning("Action1 does not answer for the missing updates; the rest waits for the next pass");
                break;
            }

            asked++;
            var ok = false;
            await IsolateAsync($"The missing updates of endpoint {wanted.EndpointId} could not be stored", async () =>
            {
                var updates = await PatchStateWriter.ReadDetailAsync(client, organization.TenantId, wanted.EndpointId, wanted.Item.Id, Logger,
                    cancellationToken);
                ok = updates is not null;
                if (await StoreDetailAsync(organization.TenantId, wanted, updates, now, cancellationToken))
                {
                    read.Add(wanted.EndpointId);
                }
            });
            failedInARow = ok ? 0 : failedInARow + 1;
        }

        if (turns.Count > asked)
        {
            Logger.LogInformation("The missing updates of {Count} endpoints wait for the next pass", turns.Count - asked);
        }

        return read;
    }

    /// <summary>Stores the list of one endpoint, when Action1 still reports it as it did. True when the list was stored.</summary>
    private async Task<bool> StoreDetailAsync(string tenantId, DetailWanted wanted, IReadOnlyList<Action1MissingUpdate>? updates, DateTime now,
        CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var state = await db.EndpointPatchStates.SingleOrDefaultAsync(s => s.EndpointId == wanted.EndpointId && s.Engine == PatchEngine.Action1 &&
                                                                           s.ExternalTenantId == tenantId && s.ExternalEndpointId == wanted.Item.Id,
            cancellationToken);
        var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == wanted.EndpointId, cancellationToken);
        if (state is null || endpoint is null || state.ClientId != endpoint.ClientId)
        {
            return false;
        }

        state.DetailAttemptedAt = now;
        var transitions = new List<AlertTransition>();
        if (updates is not null)
        {
            if (!wanted.Item.CountsKnown)
            {
                PatchStateWriter.Store(db, state, endpoint, PatchStateWriter.WithCounts(wanted.Item, updates), tenantId, now);
                var inMaintenance = (await PatchStateWriter.InMaintenanceAsync(db, endpoint.ClientId, now, cancellationToken)).Contains(endpoint.Id);
                await PatchStateWriter.AlertAsync(db, endpoint, state, inMaintenance, transitions, now, cancellationToken);
            }

            await PatchStateWriter.StoreDetailAsync(db, endpoint, updates, now, cancellationToken);
        }

        await PatchStateWriter.SaveWithNotificationsAsync(db, _notifier, transitions, cancellationToken);
        await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId), cancellationToken);
        return updates is not null;
    }

    /// <summary>Runs one part of the pass, so a failure of that part alone does not end the others.</summary>
    private async Task IsolateAsync(string failure, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (PatchStateWriter.IsFailureOfOne(ex))
        {
            Logger.LogError(ex, "{Failure}; tried again in the next pass", failure);
        }
    }

    /// <summary>
    /// Gives the missing updates and scheduled patching checks their results from the patch state just stored (0.6.0), then
    /// wakes check evaluation for those endpoints. After the patch state is saved, so a failure here never loses the sync;
    /// the next pass writes the results again. An endpoint that left patch management loses its scheduled patching checks.
    /// </summary>
    /// <param name="read">Endpoints whose missing updates are known from this pass; any other keeps the result it has.</param>
    /// <param name="scheduledFor">Endpoints whose scheduled patching checks are evaluated.</param>
    private async Task WriteCheckResultsAsync(IReadOnlyCollection<Guid> read, IReadOnlyCollection<Guid> scheduledFor, DateTime now,
        CancellationToken cancellationToken) =>
        await IsolateAsync("The results of the patch checks could not be stored", async () =>
        {
            await using var db = _dbFactory.CreateSystem();
            var written = await MissingUpdateChecks.WriteResultsAsync(db, read, now, cancellationToken);
            var (scheduled, transitions) = await ScheduledPatchingChecks.EvaluateAsync(db, scheduledFor, now, cancellationToken);
            if (written.Count == 0 && scheduled.Count == 0 && transitions.Count == 0)
            {
                return;
            }

            await PatchStateWriter.SaveWithNotificationsAsync(db, _notifier, transitions, cancellationToken);
            await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId), cancellationToken);
            foreach (var endpointId in written.Concat(scheduled).Distinct())
            {
                await _bus.PublishAsync(NotificationChannels.CheckResults, endpointId.ToString(), cancellationToken);
            }
        });

    /// <summary>
    /// Finds endpoints Action1 keeps in the organization of another client than the one they belong to in Fleeto (0.6.0),
    /// while Action1 follows the clients: an endpoint enrolled again under another client keeps its Action1 agent, and so
    /// its old organization. The Fleeto endpoint that reported the Action1 id most recently is where it would go, but the
    /// id is only the word of an agent, so the move is queued waiting for an admin to confirm it, with what
    /// <see cref="Action1Claims"/> knows about it. Managed endpoints only, and only into an organization that is mapped; the move itself is an
    /// <see cref="IntegrationOperation"/> for the workers that follow the clients.
    /// </summary>
    private async Task QueueMovesAsync(FleetoDbContext db, Integration integration,
        IReadOnlyDictionary<string, IReadOnlyList<Action1Endpoint>> reportedByTenant, DateTime now, CancellationToken cancellationToken)
    {
        var reported = reportedByTenant
            .SelectMany(t => t.Value.Select(e => (Tenant: t.Key, Id: e.Id, Key: e.Id.ToLowerInvariant())))
            .ToList();
        if (reported.Count == 0)
        {
            return;
        }

        var claims = await Action1Claims.ReadAsync(db, reported.Select(r => r.Key).Distinct().ToList(), cancellationToken);
        var tenantOfClient = integration.Mappings.ToDictionary(m => m.ClientId, m => m.ExternalTenantId);
        var waiting = (await db.IntegrationOperations.AsNoTracking()
                .Where(o => o.IntegrationId == integration.Id && o.Kind == IntegrationOperationKind.MoveEndpoint)
                .Select(o => o.ExternalEndpointId)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var item in reported)
        {
            if (Action1Claims.Decide(claims[item.Key], item.Tenant, tenantOfClient) is not { } move || !waiting.Add(item.Id))
            {
                continue;
            }

            Logger.LogWarning("Action1 endpoint {Endpoint} waits for an admin before it moves to the organization of endpoint {EndpointId}",
                item.Id, move.Owner.EndpointId);
            db.IntegrationOperations.Add(new IntegrationOperation
            {
                Id = Guid.NewGuid(),
                IntegrationId = integration.Id,
                Kind = IntegrationOperationKind.MoveEndpoint,
                TargetClientId = move.Owner.ClientId,
                ExternalTenantId = item.Tenant,
                ExternalEndpointId = item.Id,
                Name = Cut(move.Owner.Hostname, 200),
                ClaimedByEndpointId = move.CanConfirm ? move.Owner.EndpointId : null,
                LastError = Cut(move.Reason, 1000),
                NextAttemptAt = now + IntegrationFollowService.RefusedRetry,
                CreatedAt = now
            });
        }
    }

    /// <summary>One organization: match, store, alert. The caller saves.</summary>
    /// <param name="complete">False when the listing left records out, so an endpoint that is not in it may still be there.</param>
    private async Task StoreOrganizationAsync(FleetoDbContext db, IntegrationMapping mapping, OrganizationRead read, bool complete,
        List<AlertTransition> transitions, DateTime now, CancellationToken cancellationToken)
    {
        if (!await db.IntegrationMappings.AnyAsync(m => m.Id == mapping.Id && m.ExternalTenantId == mapping.ExternalTenantId, cancellationToken))
        {
            // Mapped otherwise while the organization was read: nothing of it belongs to this client any more.
            return;
        }

        // Only managed endpoints of this client, and only those whose agent reported an Action1 agent: an agent-only
        // endpoint gets nothing from patch management (CLAUDE.md, Licensing).
        var reporters = await Action1Claims.ReportersAsync(db, mapping.ClientId, null, cancellationToken);
        // Two endpoints of one client can report the same Action1 id (a cloned VM, a record left behind after enrolling again, or an
        // agent that names the id of another machine). One Action1 endpoint is one machine, so one endpoint gets its state
        // (Action1Claims.Holder) and the others none; a duplicate never stops the sync of the organization (0.9.0).
        var byExternalId = reporters.ToDictionary(g => g.Key, g => Action1Claims.Holder([.. g]), StringComparer.OrdinalIgnoreCase);

        var states = await db.EndpointPatchStates.Where(p => p.ClientId == mapping.ClientId).ToListAsync(cancellationToken);
        var statesByEndpoint = states.ToDictionary(p => p.EndpointId);
        var seen = new HashSet<Guid>();
        var inMaintenance = await PatchStateWriter.InMaintenanceAsync(db, mapping.ClientId, now, cancellationToken);

        var compliant = new List<Guid>();
        foreach (var item in read.Reported)
        {
            if (!byExternalId.TryGetValue(item.Id, out var endpoint))
            {
                // An endpoint of the organization that Fleeto does not manage, or one whose agent has not reported its
                // Action1 id yet. Nothing to store: patch state exists only for endpoints Fleeto knows.
                continue;
            }

            seen.Add(endpoint.Id);
            statesByEndpoint.TryGetValue(endpoint.Id, out var existing);
            var state = PatchStateWriter.Store(db, existing, endpoint, item, mapping.ExternalTenantId, now);
            statesByEndpoint[endpoint.Id] = state;

            if (item.CountsKnown && state.IsCompliant)
            {
                compliant.Add(endpoint.Id);
                state.DetailAttemptedAt = null;
                read.UpToDate.Add(endpoint.Id);
            }
            else
            {
                read.Wanted.Add(new DetailWanted(endpoint.Id, item, state.DetailAttemptedAt));
            }

            await PatchStateWriter.AlertAsync(db, endpoint, state, inMaintenance.Contains(endpoint.Id), transitions, now, cancellationToken);
            read.Seen.Add(endpoint.Id);
        }

        read.Wanted = [.. read.Wanted.OrderBy(w => w.AttemptedAt ?? DateTime.MinValue).ThenByDescending(w => w.Item.MissingCritical > 0).ThenBy(w => w.EndpointId)];
        await db.EndpointMissingUpdates.Where(u => compliant.Contains(u.EndpointId)).ExecuteDeleteAsync(cancellationToken);

        // Endpoints the product no longer reports lose their state: saying nothing is better than showing a state that
        // was true a week ago. Not after a listing that left something out: an endpoint is gone only when Action1 says so.
        if (!complete)
        {
            Logger.LogWarning("Action1 listed endpoints of organization {Tenant} twice or without a readable id; no endpoint is forgotten in this pass",
                mapping.ExternalTenantId);
        }

        foreach (var gone in !complete ? [] : states.Where(s => !seen.Contains(s.EndpointId) && s.ExternalTenantId == mapping.ExternalTenantId))
        {
            read.Gone.Add(gone.EndpointId);
            await PatchStateWriter.ForgetAsync(db, gone, transitions, now, PatchStateWriter.GoneReason, cancellationToken);
        }

        // Both online with one Action1 agent: somebody has to look which machine runs it. The endpoint without the state gets the alert.
        var claims = reporters
            .SelectMany(g => g.Where(r => r.Endpoint.IsOnline && byExternalId[g.Key].IsOnline && r.Endpoint.Id != byExternalId[g.Key].Id)
                .Select(r => (r.Endpoint, Holder: byExternalId[g.Key])))
            .ToList();
        await PatchStateWriter.ClaimAlertsAsync(db, mapping.ClientId, claims, inMaintenance, transitions, now, cancellationToken);
    }

    private static string Cut(string value, int max) => SafeText.Cut(value, max);
}
