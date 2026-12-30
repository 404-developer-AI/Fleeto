using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Carries out what a technician asked about the patch management of one endpoint (0.6.0): read it from the product now
/// instead of at the next sync of its organization, or remove it from the product, which uninstalls the product's agent.
/// <para>
/// Web writes the request because only the workers can reach the product; this service makes the calls and writes the
/// outcome on the request, which the Patches tab shows. A sync of one endpoint costs a handful of calls against the
/// request budget of the whole instance, and web allows one per endpoint a minute.
/// </para>
/// </summary>
public sealed class PatchRequestService : WorkerLoop
{
    /// <summary>Requests handled in one pass; the rest waits for the next, so a burst cannot starve the patch sync.</summary>
    public const int MaxPerPass = 5;

    public const string RemovedReason = "The Action1 agent was removed from this endpoint.";

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly Action1ClientFactory _clients;
    private readonly AlertNotificationService _notifier;
    private readonly LicenseService _licenses;
    private IDisposable? _subscription;
    private IDisposable? _operations;

    public PatchRequestService(IFleetoDbContextFactory dbFactory, INotificationBus bus, Action1ClientFactory clients,
        AlertNotificationService notifier, LicenseService licenses, WorkerHeartbeat heartbeat, TimeProvider time, ILogger<PatchRequestService> logger)
        : base("patch-requests", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _clients = clients;
        _notifier = notifier;
        _licenses = licenses;
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(10);

    protected override void OnStarting()
    {
        _subscription = _bus.Subscribe(NotificationChannels.PatchRequests, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });
        // Web wakes the workers on this channel when it asks for the removal of an endpoint that leaves Fleeto (0.6.0).
        _operations = _bus.Subscribe(NotificationChannels.Integrations, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });
    }

    protected override void OnStopping()
    {
        _subscription?.Dispose();
        _operations?.Dispose();
    }

    protected override Task<bool> RunOnceAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

    /// <summary>
    /// One pass over the waiting requests, oldest first. Returns true when more wait. Every request and every removal has a context of its
    /// own: one that cannot be carried out or stored ends with a reason and never holds up the others.
    /// </summary>
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        List<Guid> pending;
        List<(Guid Id, Guid IntegrationId)> removals;
        Integration? integration;
        LicenseStatus license;
        await using (var db = _dbFactory.CreateSystem())
        {
            pending = await db.PatchRequests.Where(r => r.CompletedAt == null)
                .OrderBy(r => r.RequestedAt)
                .Select(r => r.Id)
                .Take(MaxPerPass + 1)
                .ToListAsync(cancellationToken);
            var start = Time.GetUtcNow().UtcDateTime;
            removals = [.. (await db.IntegrationOperations.AsNoTracking()
                    .Where(o => o.Kind == IntegrationOperationKind.RemoveEndpoint && o.NextAttemptAt <= start)
                    .OrderBy(o => o.CreatedAt)
                    .Take(MaxPerPass + 1)
                    .Select(o => new { o.Id, o.IntegrationId })
                    .ToListAsync(cancellationToken))
                .Select(o => (o.Id, o.IntegrationId))];
            if (pending.Count == 0 && removals.Count == 0)
            {
                return false;
            }

            integration = await db.Integrations.AsNoTracking().Include(i => i.Mappings)
                .SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
            license = await _licenses.GetStatusAsync(db, cancellationToken);
        }

        using var client = integration is { Enabled: true } ? _clients.TryCreate(integration) : null;
        foreach (var id in pending.Take(MaxPerPass))
        {
            try
            {
                await HandleAsync(id, integration, client, license, cancellationToken);
            }
            catch (Exception ex) when (PatchStateWriter.IsFailureOfOne(ex))
            {
                Logger.LogError(ex, "Patch request {RequestId} could not be carried out", id);
                await FailAsync(id, cancellationToken);
            }
        }

        if (client is not null && integration is { Enabled: true })
        {
            foreach (var (id, _) in removals.Take(MaxPerPass).Where(o => o.IntegrationId == integration.Id))
            {
                try
                {
                    await using var db = _dbFactory.CreateSystem();
                    if (await db.IntegrationOperations.SingleOrDefaultAsync(o => o.Id == id, cancellationToken) is { } operation)
                    {
                        await RemoveEndpointAsync(db, client, operation, cancellationToken);
                    }
                }
                catch (Exception ex) when (PatchStateWriter.IsFailureOfOne(ex))
                {
                    Logger.LogError(ex, "The removal {OperationId} of an Action1 endpoint could not be stored", id);
                    await PutOffAsync(id, cancellationToken);
                }
            }
        }

        // Removals wait while Action1 cannot be reached with these credentials: going on at once would find the same ones again.
        return pending.Count > MaxPerPass || (client is not null && removals.Count > MaxPerPass);
    }

    private async Task HandleAsync(Guid requestId, Integration? integration, Action1Client? client, LicenseStatus license, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        if (await db.PatchRequests.SingleOrDefaultAsync(r => r.Id == requestId && r.CompletedAt == null, cancellationToken) is not { } request)
        {
            // Gone with its endpoint since the pass began.
            return;
        }

        var now = Time.GetUtcNow().UtcDateTime;
        var outcome = new Outcome();
        var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == request.EndpointId, cancellationToken);
        var mapping = integration?.Mappings.FirstOrDefault(m => m.ClientId == request.ClientId);
        string? failure;
        if (integration is not { Enabled: true })
        {
            failure = "Patch management is not connected. Check Settings, Integrations.";
        }
        else if (client is null)
        {
            failure = "The Action1 credentials could not be read. Enter them again in Settings, Integrations.";
        }
        else if (endpoint is null || TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed)
        {
            failure = "This endpoint is not managed, so patch management does not apply to it.";
        }
        else if (request.Kind == PatchRequestKind.RemoveAgent)
        {
            failure = await RemoveAsync(db, client, request, endpoint, outcome, now, cancellationToken);
        }
        else if (mapping is null)
        {
            failure = "No Action1 organization is mapped to this client. Map one in Settings, Integrations.";
        }
        else
        {
            failure = await SyncAsync(db, client, mapping, endpoint, outcome, now, cancellationToken);
        }

        request.CompletedAt = now;
        request.Failure = failure is null ? null : Cut(failure, 1000);
        await FinishAsync(db, request, outcome, now, cancellationToken);
    }

    /// <summary>Ends a request that could not be carried out or stored, in a context without what went wrong.</summary>
    private async Task FailAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        const string failure = "Fleeto could not carry this out: the outcome could not be stored. Try again; the log of the workers has the cause.";
        await db.PatchRequests.Where(r => r.Id == requestId && r.CompletedAt == null)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.CompletedAt, now).SetProperty(x => x.Failure, failure), cancellationToken);
        await _bus.PublishAsync(NotificationChannels.PatchRequests, requestId.ToString(), cancellationToken);
    }

    /// <summary>Plans the next attempt of a removal whose outcome could not be stored; asking Action1 again for an endpoint that is gone is harmless.</summary>
    private async Task PutOffAsync(Guid operationId, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var next = Time.GetUtcNow().UtcDateTime + TimeSpan.FromHours(1);
        const string failure = "Fleeto could not store the outcome of this removal. It tries again; the log of the workers has the cause.";
        await db.IntegrationOperations.Where(o => o.Id == operationId)
            .ExecuteUpdateAsync(o => o.SetProperty(x => x.NextAttemptAt, next).SetProperty(x => x.LastError, failure)
                .SetProperty(x => x.Attempts, x => x.Attempts + 1), cancellationToken);
    }

    /// <summary>
    /// Why a removal that waited must not be carried out any more, or null when it may (after 0.9.1). An endpoint that is managed again while the
    /// instance patches with Action1 keeps its agent; a deleted one, an agent-only one and every one of an instance that patches with Fleeto
    /// still loses it. Never while another endpoint has the same Action1 agent.
    /// </summary>
    private static async Task<string?> RemovalProblemAsync(FleetoDbContext db, IntegrationOperation operation, CancellationToken cancellationToken)
    {
        var own = operation.ClaimedByEndpointId;
        if (own is null && await Action1Claims.HoldersAsync(db, operation.ExternalEndpointId, cancellationToken) is [var only] &&
            string.Equals(only.Hostname, operation.Name, StringComparison.OrdinalIgnoreCase))
        {
            // A removal of 0.9.1 or older names only the host.
            own = only.EndpointId;
        }

        var endpoint = own is null
            ? null
            : await db.Endpoints.AsNoTracking().Where(e => e.Id == own).Select(e => new { e.ClientId, e.Hostname, e.Tier }).SingleOrDefaultAsync(cancellationToken);
        if (endpoint is { Tier: EndpointTier.Managed } && await PatchManagers.GetAsync(db, cancellationToken) == PatchManager.Action1)
        {
            return $"{endpoint.Hostname} is managed again, so its Action1 agent was not removed. Dismiss this here; to remove the agent, choose " +
                   "Remove Action1 agent on the Patches tab of the endpoint.";
        }

        return await Action1Claims.RemovalProblemAsync(db, operation.ExternalEndpointId, own, endpoint?.ClientId, cancellationToken);
    }

    /// <summary>
    /// Removes an endpoint that left Fleeto, or went to agent-only, from its Action1 organization, which uninstalls its
    /// Action1 agent (0.6.0). Judged again right before it is asked (<see cref="RemovalProblemAsync"/>). A failure stays in Settings,
    /// Integrations under "Waiting for Action1" until it succeeds or an admin dismisses it. An endpoint that still exists loses its patch
    /// state at once, and Fleeto does not install the agent on it again by itself.
    /// </summary>
    private async Task RemoveEndpointAsync(FleetoDbContext db, Action1Client client, IntegrationOperation operation, CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        if (await RemovalProblemAsync(db, operation, cancellationToken) is { } problem)
        {
            operation.LastError = Cut(problem, 1000);
            operation.NextAttemptAt = IntegrationOperation.Never;
            var ownClientId = await db.Endpoints.Where(e => e.Id == operation.ClaimedByEndpointId).Select(e => (Guid?)e.ClientId)
                .SingleOrDefaultAsync(cancellationToken);
            db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.PatchAgentRemovalEnded, "Endpoint",
                operation.ClaimedByEndpointId?.ToString() ?? operation.ExternalEndpointId, ownClientId, AuditActorType.System, "fleeto-workers",
                "fleeto-workers", new
                {
                    Hostname = operation.Name,
                    Removed = false,
                    Failure = problem,
                    Action1EndpointId = operation.ExternalEndpointId
                }), now));
            await db.SaveChangesAsync(cancellationToken);
            Logger.LogWarning("Action1 endpoint {Endpoint} was not removed: {Message}", operation.ExternalEndpointId, problem);
            return;
        }

        var removed = await client.DeleteEndpointAsync(operation.ExternalTenantId, operation.ExternalEndpointId, cancellationToken);
        if (!removed.Ok)
        {
            operation.Attempts++;
            operation.LastError = Cut(removed.Permanent
                ? $"{removed.Message} Check that the role of the Action1 API credentials may manage endpoints."
                : $"Action1 did not answer: {removed.Message}", 1000);
            operation.NextAttemptAt = now + (removed.Permanent
                ? TimeSpan.FromHours(6)
                : TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(operation.Attempts, 6)))));
            await db.SaveChangesAsync(cancellationToken);
            Logger.LogWarning("Removing Action1 endpoint {Endpoint} failed: {Message}", operation.ExternalEndpointId, removed.Message);
            return;
        }

        // With the ones for the same agent that Fleeto did not carry out: there is nothing left to remove.
        db.IntegrationOperations.RemoveRange(await db.IntegrationOperations
            .Where(o => o.Id == operation.Id || (o.IntegrationId == operation.IntegrationId && o.Kind == IntegrationOperationKind.RemoveEndpoint &&
                                                 o.NextAttemptAt == IntegrationOperation.Never && o.ExternalTenantId == operation.ExternalTenantId &&
                                                 o.ExternalEndpointId == operation.ExternalEndpointId))
            .ToListAsync(cancellationToken));
        var outcome = new Outcome();
        var key = operation.ExternalEndpointId.ToLower();
        // Only what belongs to the organization the endpoint was removed from: the patch state Action1 reported there, and
        // the endpoints of the client mapped to it. The Action1 id is the word of an agent, and Action1 counts an id it
        // does not hold in that organization as gone, so that answer says nothing about endpoints of other clients.
        var ownerClientId = await db.IntegrationMappings.AsNoTracking()
            .Where(m => m.IntegrationId == operation.IntegrationId && m.ExternalTenantId == operation.ExternalTenantId)
            .Select(m => (Guid?)m.ClientId)
            .FirstOrDefaultAsync(cancellationToken);
        var states = await db.EndpointPatchStates
            .Where(s => s.ExternalEndpointId.ToLower() == key && s.ExternalTenantId == operation.ExternalTenantId)
            .ToListAsync(cancellationToken);
        foreach (var state in states)
        {
            await PatchStateWriter.ForgetAsync(db, state, outcome.Transitions, now, RemovedReason, cancellationToken);
        }

        var endpoints = await (from e in db.Endpoints
                               join i in db.InventorySnapshots on e.Id equals i.EndpointId
                               where i.Action1AgentId.ToLower() == key && ownerClientId != null && e.ClientId == ownerClientId
                               select new { e.Id, e.ClientId, e.Hostname })
            .ToListAsync(cancellationToken);
        endpoints.AddRange((await db.Endpoints.AsNoTracking()
                .Where(e => states.Select(s => s.EndpointId).Contains(e.Id))
                .Select(e => new { e.Id, e.ClientId, e.Hostname })
                .ToListAsync(cancellationToken))
            .Where(e => endpoints.All(x => x.Id != e.Id)));
        foreach (var endpoint in endpoints)
        {
            var row = await db.Action1AgentInstallStates.SingleOrDefaultAsync(a => a.EndpointId == endpoint.Id, cancellationToken);
            if (row is null)
            {
                row = new Action1AgentInstallState { EndpointId = endpoint.Id, ClientId = endpoint.ClientId };
                db.Action1AgentInstallStates.Add(row);
            }

            row.Status = Action1AgentStatus.Removed;
            row.RemovalId = operation.Id;
            row.Attempts = 0;
            row.Failure = null;
            row.NextAttemptAt = null;
            row.JobSucceededAt = null;
            row.AgentReportedAt = null;
            row.UpdatedAt = now;
        }

        var ids = endpoints.Select(e => e.Id).ToList();
        if (ids.Count > 0)
        {
            outcome.Transitions.AddRange(await MissingUpdateChecks.ForgetAsync(db, ids, now, cancellationToken));
            var (_, transitions) = await ScheduledPatchingChecks.EvaluateAsync(db, ids, now, cancellationToken);
            outcome.Transitions.AddRange(transitions);
        }

        var first = endpoints.FirstOrDefault();
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.PatchAgentRemovalEnded, "Endpoint",
            first?.Id.ToString() ?? operation.ExternalEndpointId, first?.ClientId, AuditActorType.System, "fleeto-workers", "fleeto-workers", new
            {
                Hostname = operation.Name,
                Removed = true,
                Action1EndpointId = operation.ExternalEndpointId,
                StillInFleeto = first is not null
            }), now));
        await PatchStateWriter.SaveWithNotificationsAsync(db, _notifier, outcome.Transitions, cancellationToken);
        await AlertCleanup.PublishAsync(_bus, outcome.Transitions.Select(t => t.AlertId), cancellationToken);
        foreach (var id in ids)
        {
            await _bus.PublishAsync(NotificationChannels.PatchRequests, id.ToString(), cancellationToken);
        }

        Logger.LogInformation("Action1 endpoint {Endpoint} of {Name} removed", operation.ExternalEndpointId, operation.Name);
    }

    /// <summary>
    /// Reads one endpoint from the product as the sync of its organization would, and the automation of its patch policy
    /// with it: the next run, and a run that just happened as a scheduled deployment. Returns the cause of a failure.
    /// </summary>
    private async Task<string?> SyncAsync(FleetoDbContext db, Action1Client client, IntegrationMapping mapping, Endpoint endpoint, Outcome outcome,
        DateTime now, CancellationToken cancellationToken)
    {
        var agentId = await db.InventorySnapshots.AsNoTracking()
            .Where(i => i.EndpointId == endpoint.Id)
            .Select(i => i.Action1AgentId)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrEmpty(agentId))
        {
            return "The Fleeto agent reports no Action1 agent on this endpoint, so there is nothing to read from Action1. Install the Action1 agent first.";
        }

        // As in the sync of the organization: an endpoint never takes the state of another one that is online by asking for a sync.
        var reporters = (await Action1Claims.ReportersAsync(db, endpoint.ClientId, agentId, cancellationToken))[agentId].ToList();
        if (reporters.Count > 0 && Action1Claims.Holder(reporters) is var holder && holder.Id != endpoint.Id)
        {
            return $"Endpoint {holder.Hostname} reports the same Action1 agent and has its patch state. Check which machine runs this Action1 agent.";
        }

        var existing = await db.EndpointPatchStates.SingleOrDefaultAsync(s => s.EndpointId == endpoint.Id, cancellationToken);
        var read = await client.GetEndpointAsync(mapping.ExternalTenantId, agentId, cancellationToken);
        if (!read.Ok)
        {
            return $"Action1 could not be read: {read.Message}";
        }

        if (read.Value is not { } reported)
        {
            if (existing is not null && existing.ExternalTenantId == mapping.ExternalTenantId)
            {
                await PatchStateWriter.ForgetAsync(db, existing, outcome.Transitions, now, PatchStateWriter.GoneReason, cancellationToken);
                outcome.Gone = true;
            }

            outcome.Evaluate = true;
            return "Action1 does not hold this endpoint in the organization of this client. Check in the Action1 console where its agent registered.";
        }

        var wasCompliant = existing?.IsCompliant ?? true;
        var item = reported.Endpoint;
        string? failure = null;
        IReadOnlyList<Action1MissingUpdate>? updates = null;
        var complete = item is { MissingCritical: 0, MissingOther: 0 };
        if (!complete)
        {
            // Action1 may leave the counts out of a single endpoint: the list of missing updates then gives them.
            updates = await PatchStateWriter.ReadDetailAsync(client, mapping.ExternalTenantId, endpoint.Id, agentId, Logger, cancellationToken);
            if (updates is null)
            {
                failure = "The missing updates of this endpoint could not be read from Action1, so the tab shows what was read before. Try again in a few minutes.";
            }
            else if (!item.CountsKnown)
            {
                item = PatchStateWriter.WithCounts(item, updates);
            }
        }

        var state = PatchStateWriter.Store(db, existing, endpoint, item, mapping.ExternalTenantId, now);
        state.DetailAttemptedAt = complete ? null : now;
        if (complete)
        {
            await PatchStateWriter.ClearDetailAsync(db, endpoint.Id, cancellationToken);
        }
        else if (updates is not null)
        {
            await PatchStateWriter.StoreDetailAsync(db, endpoint, updates, now, cancellationToken);
        }

        var inMaintenance = (await PatchStateWriter.InMaintenanceAsync(db, endpoint.ClientId, now, cancellationToken)).Contains(endpoint.Id);
        await PatchStateWriter.AlertAsync(db, endpoint, state, inMaintenance, outcome.Transitions, now, cancellationToken);
        // Only a list read now gives the checks a result: with an older one they would count updates that are installed.
        outcome.Synced = complete || updates is not null;
        outcome.Evaluate = true;

        if (state.AutomationId is { } automationId &&
            await db.IntegrationAutomations.SingleOrDefaultAsync(a => a.Id == automationId, cancellationToken) is { ExternalAutomationId: { } externalId } row)
        {
            var automation = await client.GetAutomationAsync(row.ExternalTenantId, externalId, cancellationToken);
            if (automation is { Ok: true, Value: null })
            {
                // Removed in the Action1 console: the automations of patch policies create it again.
                row.ExternalAutomationId = null;
                row.NextRunAt = null;
                row.UpdatedAt = now;
            }
            else if (automation is { Ok: true, Value: { } info })
            {
                if (ScheduledDeployments.NeedsRuns(info) &&
                    await client.ListAutomationRunsAsync(row.ExternalTenantId, cancellationToken) is { Ok: true, Value: { } runs })
                {
                    info = ScheduledDeployments.WithRun(info, runs, now);
                }

                outcome.Started = await ScheduledDeployments.RecordAsync(db, row, info, now, cancellationToken);
            }
            else
            {
                Logger.LogInformation("The automation of endpoint {EndpointId} could not be read: {Message}", endpoint.Id, automation.Message);
            }
        }

        if (wasCompliant != state.IsCompliant)
        {
            Logger.LogInformation("Endpoint {EndpointId} synced by request: {Critical} critical and {Other} other updates missing", endpoint.Id,
                state.MissingCritical, state.MissingOther);
        }

        return failure;
    }

    /// <summary>
    /// Removes the endpoint from its organization, after which Action1 uninstalls its agent, and forgets its patch state at
    /// once instead of at the next sync. Judged again right before it is asked: the user, and whether another endpoint has the same Action1
    /// agent. Returns the cause of a failure.
    /// </summary>
    private async Task<string?> RemoveAsync(FleetoDbContext db, Action1Client client, PatchRequest request, Endpoint endpoint, Outcome outcome,
        DateTime now, CancellationToken cancellationToken)
    {
        string? failure = null;
        if (request.ExternalTenantId.Length == 0 || request.ExternalEndpointId.Length == 0)
        {
            failure = "Action1 did not report this endpoint when the removal was asked, so there was nothing to remove.";
        }
        else if (!await ScriptCheckResolver.UserHasPermissionAsync(db, request.RequestedByUserId, Permissions.Action1AgentRemove, cancellationToken) ||
                 !await UserAccessResolver.MayReachAsync(db, request.RequestedByUserId, endpoint.ClientId, endpoint.SiteId, endpoint.Id, cancellationToken))
        {
            failure = "The user who asked for this may no longer remove the Action1 agent from this endpoint, so nothing was removed.";
        }
        else if (await Action1Claims.RemovalProblemAsync(db, request.ExternalEndpointId, endpoint.Id, endpoint.ClientId, cancellationToken) is { } problem)
        {
            failure = problem;
        }
        else
        {
            var removed = await client.DeleteEndpointAsync(request.ExternalTenantId, request.ExternalEndpointId, cancellationToken);
            if (!removed.Ok)
            {
                failure = removed.Permanent
                    ? $"{removed.Message} Check that the role of the Action1 API credentials may manage endpoints."
                    : $"Action1 did not answer: {removed.Message} Try again in a few minutes.";
            }
        }

        if (failure is null &&
            await db.EndpointPatchStates.SingleOrDefaultAsync(s => s.EndpointId == endpoint.Id && s.ExternalEndpointId == request.ExternalEndpointId,
                cancellationToken) is { } state)
        {
            await PatchStateWriter.ForgetAsync(db, state, outcome.Transitions, now, RemovedReason, cancellationToken);
            outcome.Gone = true;
            outcome.Evaluate = true;
        }

        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.PatchAgentRemovalEnded, "Endpoint", endpoint.Id.ToString(), endpoint.ClientId,
            AuditActorType.System, "fleeto-workers", "fleeto-workers", new
            {
                endpoint.Hostname,
                Removed = failure is null,
                Failure = failure,
                RequestedBy = request.RequestedByName
            }), now));
        Logger.LogInformation("Removal of the Action1 agent of endpoint {EndpointId}: {Outcome}", endpoint.Id, failure ?? "done");
        return failure;
    }

    /// <summary>
    /// Saves a request with what follows from it, completely or not at all: the checks Fleeto evaluates from the patch state, the alerts
    /// that changed, and the notifications the Patches tab and the deployment service wait for.
    /// </summary>
    private async Task FinishAsync(FleetoDbContext db, PatchRequest request, Outcome outcome, DateTime now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var endpointIds = new[] { request.EndpointId };
        var written = new List<Guid>();
        if (outcome.Synced)
        {
            written.AddRange(await MissingUpdateChecks.WriteResultsAsync(db, endpointIds, now, cancellationToken));
        }

        if (outcome.Gone)
        {
            outcome.Transitions.AddRange(await MissingUpdateChecks.ForgetAsync(db, endpointIds, now, cancellationToken));
        }

        if (outcome.Evaluate)
        {
            var (scheduled, transitions) = await ScheduledPatchingChecks.EvaluateAsync(db, endpointIds, now, cancellationToken);
            written.AddRange(scheduled);
            outcome.Transitions.AddRange(transitions);
        }

        await PatchStateWriter.SaveWithNotificationsAsync(db, _notifier, outcome.Transitions, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await AlertCleanup.PublishAsync(_bus, outcome.Transitions.Select(t => t.AlertId), cancellationToken);
        foreach (var endpointId in written.Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.CheckResults, endpointId.ToString(), cancellationToken);
        }

        if (outcome.Started is { } deployment)
        {
            await _bus.PublishAsync(NotificationChannels.PatchDeployments, deployment.Id.ToString(), cancellationToken);
        }

        await _bus.PublishAsync(NotificationChannels.PatchRequests, request.Id.ToString(), cancellationToken);
    }

    private static string Cut(string value, int max) => SafeText.Cut(value, max);

    /// <summary>What a request changed, for the work that follows its save.</summary>
    private sealed class Outcome
    {
        public List<AlertTransition> Transitions { get; } = [];

        /// <summary>The patch state was read: the missing updates checks get a result.</summary>
        public bool Synced { get; set; }

        /// <summary>The patch state is gone: the missing updates checks lose theirs.</summary>
        public bool Gone { get; set; }

        /// <summary>The scheduled patching checks are evaluated again.</summary>
        public bool Evaluate { get; set; }

        /// <summary>A scheduled deployment was found while reading the automation.</summary>
        public PatchDeployment? Started { get; set; }
    }
}
