using System.Security.Cryptography;
using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Keeps the patch policies of Fleeto as scheduled automations in Action1 (0.6.0).
/// <list type="bullet">
/// <item>Per mapped client and per patch policy that applies to at least one of its managed endpoints Action1 knows, one
/// automation in the client's organization, whose targets are exactly those endpoints (<see cref="EffectivePolicyRules"/>).</item>
/// <item>A change to the policy or its targets rewrites the automation; one that was removed in the console is created again.</item>
/// <item>An automation nobody needs any more (policy deleted, no targets left, client unmapped or deleted) is removed.</item>
/// <item>The automations of an organization that Fleeto did not make are recorded on the mapping, for the warning in the UI.</item>
/// </list>
/// Fleeto only touches automations it made: it knows them by the id it stored. Only when the answer to a creation was lost it looks for the
/// name that holds the id of its own row (0.9.1). Every call counts against the request budget of the whole instance, so a pass makes at
/// most <see cref="MaxWorkPerPass"/> calls.
/// </summary>
public sealed class PatchAutomationService : WorkerLoop
{
    public const int MaxWorkPerPass = 10;

    /// <summary>Deletions in one pass, so that automations nobody needs never hold back the ones that are.</summary>
    public const int MaxRemovalsPerPass = MaxWorkPerPass / 2;

    /// <summary>How often the automations of each organization are read, to find removed ones and the ones Fleeto does not manage.</summary>
    public static readonly TimeSpan ReadInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// How long after its planned run an automation is read again, so the run shows as a scheduled deployment within minutes
    /// instead of within the hour (0.6.0).
    /// </summary>
    public static readonly TimeSpan RunReadDelay = TimeSpan.FromMinutes(5);

    /// <summary>After Action1 refused an automation, it is tried again after this long unless the policy or its targets change.</summary>
    public static readonly TimeSpan RefusedRetry = TimeSpan.FromMinutes(30);

    /// <summary>How often Fleeto looks for an automation Action1 may have created without saying so, until <see cref="RefusedRetry"/> passed.</summary>
    public static readonly TimeSpan LookupInterval = TimeSpan.FromMinutes(5);

    /// <summary>How long an organization whose automations could not be read waits, so it does not stand in front of the others.</summary>
    public static readonly TimeSpan FailedReadRetry = TimeSpan.FromMinutes(15);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly Action1ClientFactory _clients;
    private readonly LicenseService _licenses;
    private readonly CircuitBreaker _breaker;

    /// <summary>Organizations whose automations could not be read or stored, until when they wait; forgotten at a restart.</summary>
    private readonly Dictionary<string, DateTime> _leftAlone = new(StringComparer.Ordinal);
    private IDisposable? _subscription;

    public PatchAutomationService(IFleetoDbContextFactory dbFactory, INotificationBus bus, Action1ClientFactory clients, LicenseService licenses,
        WorkerHeartbeat heartbeat, TimeProvider time, ILogger<PatchAutomationService> logger)
        : base("patch-automations", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _clients = clients;
        _licenses = licenses;
        _breaker = new CircuitBreaker(failureThreshold: 3, pause: TimeSpan.FromMinutes(15), time);
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(15);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.Integrations, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await SyncAsync(cancellationToken);
        return false;
    }

    /// <summary>
    /// One pass: removals first, so a policy that moved does not briefly run twice, then creations and changes, then reads. Every outcome is
    /// stored right after its call (0.9.1), so nothing that happens later in the pass can lose the id of an automation.
    /// </summary>
    public async Task SyncAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var integration = await db.Integrations.AsNoTracking().SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        // Being removed goes on while it is switched off: that is how web leaves it, so nothing else starts new work.
        if (integration is null || (!integration.Enabled && integration.RemovalRequestedAt is null) || _breaker.IsOpen)
        {
            return;
        }

        var removing = integration.RemovalRequestedAt is not null;
        using var client = _clients.TryCreate(integration);
        if (client is null)
        {
            if (removing && await db.IntegrationAutomations.AnyAsync(a => a.IntegrationId == integration.Id, cancellationToken))
            {
                const string unreadable = "The Action1 credentials could not be read, so Fleeto cannot delete its automations.";
                await db.IntegrationAutomations.Where(a => a.IntegrationId == integration.Id && a.LastError != unreadable)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.LastError, unreadable), cancellationToken);
                return;
            }

            if (!removing)
            {
                return;
            }
        }

        var now = Time.GetUtcNow().UtcDateTime;
        var pass = new Pass(db, client!, integration, now);
        IReadOnlyList<PatchDeployment> started = [];
        try
        {
            var wanted = removing ? [] : await WantedAsync(db, integration.Id, cancellationToken);
            pass.Rows.AddRange(await db.IntegrationAutomations.Where(a => a.IntegrationId == integration.Id).ToListAsync(cancellationToken));

            await RemoveUnwantedAsync(pass, wanted, cancellationToken);
            if (removing)
            {
                if (pass.Rows.Count == 0)
                {
                    await FinishRemovalAsync(db, integration, now, cancellationToken);
                }
            }
            else
            {
                await WriteWantedAsync(pass, wanted, cancellationToken);
                await LinkEndpointsAsync(wanted, pass.Rows, now, cancellationToken);
                started = await ReadOrganizationsAsync(pass, cancellationToken);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            // An admin removed the integration while this pass was busy; its rows went with it.
            Logger.LogInformation("The Action1 integration changed while its automations were written; the next pass goes on");
        }

        if (pass.Failures.RecordOn(_breaker))
        {
            Logger.LogWarning("Keeping patch policies in Action1 failed repeatedly; pausing until {OpenUntil}", _breaker.OpenUntil);
        }

        foreach (var deployment in started)
        {
            await _bus.PublishAsync(NotificationChannels.PatchDeployments, deployment.Id.ToString(), cancellationToken);
        }
    }

    /// <summary>
    /// Deletes the automations nobody needs any more. They take at most half of the work of a pass, and one that failed waits, so a few
    /// Action1 does not let go never keep new and changed patch policies from being written.
    /// </summary>
    private async Task RemoveUnwantedAsync(Pass pass, Dictionary<(Guid ClientId, Guid PatchPolicyId), Target> wanted, CancellationToken cancellationToken)
    {
        var limit = pass.Integration.RemovalRequestedAt is null ? MaxRemovalsPerPass : MaxWorkPerPass;
        var unwanted = pass.Rows
            .Where(r => !wanted.TryGetValue((r.ClientId, r.PatchPolicyId), out var target) || target.TenantId != r.ExternalTenantId)
            .OrderBy(r => r.RemovalFailedAt ?? DateTime.MinValue).ThenBy(r => r.CreatedAt).ToList();
        foreach (var row in unwanted)
        {
            // A new request of an admin to remove the integration tries every automation again.
            if (!StoredTimes.IsDue(row.RemovalFailedAt, RefusedRetry, pass.Now) &&
                !(pass.Integration.RemovalRequestedAt is { } asked && row.RemovalFailedAt < asked))
            {
                continue;
            }

            if (row.ExternalAutomationId is null && row.CreateStartedAt is not null)
            {
                if (limit-- <= 0 || !pass.Spend())
                {
                    return;
                }

                var found = await FindAsync(pass, row, cancellationToken);
                if (found.Problem is not null)
                {
                    row.RemovalFailedAt = pass.Now;
                    await FailedAsync(pass, row, found.Problem, cancellationToken);
                    if (pass.Failures.Stop)
                    {
                        return;
                    }

                    continue;
                }

                if (found.Id is null && !StoredTimes.IsDue(row.CreateStartedAt, RefusedRetry, pass.Now))
                {
                    row.RemovalFailedAt = pass.Now;
                    await FailedAsync(pass, row, UnknownOutcome, cancellationToken);
                    continue;
                }

                (row.ExternalAutomationId, row.CreateStartedAt) = (found.Id, null);
                await pass.Db.SaveChangesAsync(CancellationToken.None);
            }

            if (row.ExternalAutomationId is { } automationId)
            {
                if (limit-- <= 0 || !pass.Spend())
                {
                    return;
                }

                var deleted = await pass.Client.DeleteAutomationAsync(row.ExternalTenantId, automationId, cancellationToken);
                pass.Failures.Record(deleted.Ok, deleted.Permanent);
                if (!deleted.Ok)
                {
                    row.RemovalFailedAt = pass.Now;
                    var reason = Reason(deleted);
                    await FailedAsync(pass, row, wanted.ContainsKey((row.ClientId, row.PatchPolicyId))
                        ? $"The client is now mapped to another Action1 organization, and the automation in the earlier one could not be deleted. {reason} " +
                          "Fleeto schedules the patch policy in the new organization once it is gone; you can also delete it in the Action1 console."
                        : reason, cancellationToken);
                    if (pass.Failures.Stop)
                    {
                        return;
                    }

                    continue;
                }
            }

            pass.Db.IntegrationAutomations.Remove(row);
            pass.Rows.Remove(row);
            await pass.Db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>Creates the automations that are missing and rewrites the ones that are out of step.</summary>
    private async Task WriteWantedAsync(Pass pass, Dictionary<(Guid ClientId, Guid PatchPolicyId), Target> wanted, CancellationToken cancellationToken)
    {
        foreach (var ((clientId, policyId), target) in wanted.OrderBy(w => w.Key.ClientId).ThenBy(w => w.Key.PatchPolicyId))
        {
            if (pass.Failures.Stop)
            {
                return;
            }

            var row = pass.Rows.SingleOrDefault(r => r.ClientId == clientId && r.PatchPolicyId == policyId);
            if (row is not null && row.ExternalTenantId != target.TenantId)
            {
                // Still the automation of the organization the client had before. Writing the endpoints of the new one there would patch
                // machines from the wrong organization, so the new one waits until the old one is gone.
                continue;
            }

            if (row?.RemovalFailedAt is not null)
            {
                // Its removal failed, and meanwhile it is wanted again. An update before that may have failed too, and its error is no longer
                // here, so what Action1 has is not known: it is written once more.
                (row.RemovalFailedAt, row.LastError, row.SyncedHash) = (null, null, string.Empty);
                await pass.Db.SaveChangesAsync(CancellationToken.None);
            }

            var hash = Hash(new Action1Automation(target.Policy, target.EndpointIds));
            if (row is { ExternalAutomationId: not null, LastError: null } && row.SyncedHash == hash)
            {
                if (row.SyncedAt < target.Policy.UpdatedAt)
                {
                    // A change Action1 has nothing to do with: what it holds is the patch policy as it is now, and the Patches tab may say so.
                    row.SyncedAt = pass.Now;
                    await pass.Db.SaveChangesAsync(cancellationToken);
                }

                continue;
            }

            if (row is { ExternalAutomationId: null, CreateStartedAt: { } attempted })
            {
                if (row.LastError is not null && !StoredTimes.IsDue(row.UpdatedAt, LookupInterval, pass.Now))
                {
                    continue;
                }

                if (!pass.Spend())
                {
                    return;
                }

                var found = await FindAsync(pass, row, cancellationToken);
                if (found.Problem is not null || (found.Id is null && !StoredTimes.IsDue(attempted, RefusedRetry, pass.Now)))
                {
                    await FailedAsync(pass, row, found.Problem ?? UnknownOutcome, cancellationToken);
                    continue;
                }

                // Not in the complete list, long after the request: Action1 never made it, so it is created below.
                (row.ExternalAutomationId, row.CreateStartedAt, row.LastError, row.UpdatedAt) = (found.Id, null, null, pass.Now);
                if (found.Id is not null)
                {
                    (row.SyncedAt, row.NextRunAt) = (pass.Now, null);
                    pass.Written.Add(row.ExternalTenantId);
                }

                await pass.Db.SaveChangesAsync(CancellationToken.None);
                if (found.Id is not null && row.SyncedHash == hash)
                {
                    continue;
                }
            }

            if (row is { LastError: not null, SyncedHash: var tried } && tried == hash && !StoredTimes.IsDue(row.UpdatedAt, RefusedRetry, pass.Now))
            {
                continue;
            }

            if (!pass.Spend())
            {
                return;
            }

            if (row is null)
            {
                row = new IntegrationAutomation
                {
                    Id = Guid.NewGuid(), IntegrationId = pass.Integration.Id, ClientId = clientId, PatchPolicyId = policyId,
                    ExternalTenantId = target.TenantId, CreatedAt = pass.Now
                };
                pass.Db.IntegrationAutomations.Add(row);
                pass.Rows.Add(row);
            }

            row.SyncedHash = hash;
            var automation = new Action1Automation(target.Policy, target.EndpointIds, row.Id);
            if (row.ExternalAutomationId is { } existing)
            {
                var updated = await pass.Client.UpdateAutomationAsync(row.ExternalTenantId, existing, automation, cancellationToken);
                pass.Failures.Record(updated.Ok, updated.Permanent);
                if (!updated.Ok)
                {
                    await FailedAsync(pass, row, Reason(updated), cancellationToken);
                    continue;
                }

                if (updated.Value)
                {
                    (row.LastError, row.SyncedAt, row.UpdatedAt) = (null, pass.Now, pass.Now);
                    await pass.Db.SaveChangesAsync(CancellationToken.None);
                    // The schedule may have changed, and with it the next run: read it again in this pass.
                    pass.Written.Add(row.ExternalTenantId);
                    continue;
                }

                // Removed in the Action1 console: create it again, within the same piece of work.
                row.ExternalAutomationId = null;
            }

            await CreateAsync(pass, row, automation, cancellationToken);
        }
    }

    /// <summary>
    /// Asks Action1 to create an automation. The attempt is stored first: when the answer is lost, or Fleeto stops at this moment, the next
    /// pass looks for the automation instead of making a second one that would patch the same endpoints twice.
    /// </summary>
    private async Task CreateAsync(Pass pass, IntegrationAutomation row, Action1Automation automation, CancellationToken cancellationToken)
    {
        (row.CreateStartedAt, row.UpdatedAt) = (pass.Now, pass.Now);
        await pass.Db.SaveChangesAsync(cancellationToken);
        var created = await pass.Client.CreateAutomationAsync(row.ExternalTenantId, automation, cancellationToken);
        pass.Failures.Record(created.Ok, created.Permanent);
        if (created is { Ok: true, Value: { } id })
        {
            (row.ExternalAutomationId, row.CreateStartedAt, row.LastError) = (id, null, null);
            (row.SyncedAt, row.NextRunAt) = (pass.Now, null);
            await pass.Db.SaveChangesAsync(CancellationToken.None);
            pass.Written.Add(row.ExternalTenantId);
            return;
        }

        if (!created.OutcomeUnknown)
        {
            row.CreateStartedAt = null;
        }

        await FailedAsync(pass, row, created.OutcomeUnknown ? UnknownOutcome : Reason(created), CancellationToken.None);
    }

    /// <summary>
    /// Looks an automation up by the id of Fleeto's row in its name. A list that is not complete proves nothing, so that is a problem and
    /// not "it is not there".
    /// </summary>
    private static async Task<(string? Id, string? Problem)> FindAsync(Pass pass, IntegrationAutomation row, CancellationToken cancellationToken)
    {
        var listed = await pass.Client.ListAutomationsAsync(row.ExternalTenantId, cancellationToken);
        pass.Failures.Record(listed.Ok, listed.Permanent);
        if (!listed.Ok)
        {
            return (null, Reason(listed));
        }

        var mark = Action1Automation.Mark(row.Id);
        if (listed.Value!.FirstOrDefault(a => a.Name.Contains(mark, StringComparison.OrdinalIgnoreCase)) is { } found)
        {
            return (found.Id, null);
        }

        if (listed.Partial)
        {
            return (null, "Action1 listed automations Fleeto could not read, so it cannot tell whether the automation of this patch policy exists. " +
                          "Fleeto looks again; check the automations of the organization in the Action1 console when this stays.");
        }

        return listed.Value!.Count >= Action1Api.MaxPages * Action1Api.PageSize
            ? (null, "This Action1 organization holds more automations than Fleeto can read, so it cannot tell whether the automation of this patch policy exists. " +
                     "Delete automations nobody uses in the Action1 console.")
            : (null, null);
    }

    /// <summary>Deletes the integration an admin asked to remove, now that Action1 holds no automation of Fleeto any more.</summary>
    private async Task FinishRemovalAsync(FleetoDbContext db, Integration integration, DateTime now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.Integrations.Where(i => i.Id == integration.Id && i.RemovalRequestedAt != null).ExecuteDeleteAsync(cancellationToken) == 0)
        {
            return;
        }

        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.IntegrationRemoved, "Integration", integration.Id.ToString(), null,
            AuditActorType.System, "fleeto-workers", "fleeto-workers", new
            {
                Type = integration.Type.ToString(),
                integration.CredentialName,
                RequestedBy = integration.RemovalRequestedByName
            }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Logger.LogInformation("The Action1 integration was removed after its automations were deleted");
        await _bus.PublishAsync(NotificationChannels.Integrations, IntegrationType.Action1.ToString(), cancellationToken);
    }

    /// <summary>
    /// Records on the patch state of every endpoint which automation of Fleeto targets it (0.6.0), for the next run on the
    /// Patches tab and the scheduled patching check. Only an automation Action1 holds as Fleeto last wrote it counts; while
    /// one waits for a change, its endpoints keep what they had. A different patch policy starts the count of the check again.
    /// </summary>
    private async Task LinkEndpointsAsync(Dictionary<(Guid ClientId, Guid PatchPolicyId), Target> wanted, List<IntegrationAutomation> rows, DateTime now,
        CancellationToken cancellationToken)
    {
        // In a context of its own: an endpoint deleted at this moment fails only this step, which the next pass does again.
        await using var db = _dbFactory.CreateSystem();
        // Only the endpoints an automation targets now or should target: at 10,000 endpoints every minute counts.
        var targeted = wanted.Values.SelectMany(t => t.FleetoEndpointIds).ToList();
        var states = await db.EndpointPatchStates.Where(p => p.AutomationId != null || targeted.Contains(p.EndpointId)).ToListAsync(cancellationToken);
        var current = new Dictionary<Guid, IntegrationAutomation>();
        var waiting = new HashSet<Guid>();
        foreach (var ((clientId, policyId), target) in wanted)
        {
            var row = rows.SingleOrDefault(r => r.ClientId == clientId && r.PatchPolicyId == policyId);
            var inStep = row is { ExternalAutomationId: not null, LastError: null } && row.ExternalTenantId == target.TenantId &&
                         row.SyncedHash == Hash(new Action1Automation(target.Policy, target.EndpointIds));
            foreach (var endpointId in target.FleetoEndpointIds)
            {
                if (inStep)
                {
                    current[endpointId] = row!;
                }
                else
                {
                    waiting.Add(endpointId);
                }
            }
        }

        foreach (var state in states)
        {
            if (current.TryGetValue(state.EndpointId, out var row))
            {
                state.AutomationId = row.Id;
                if (state.ScheduledPolicyId != row.PatchPolicyId || state.ScheduledSince is null)
                {
                    state.ScheduledPolicyId = row.PatchPolicyId;
                    state.ScheduledSince = now;
                }
            }
            else if (!waiting.Contains(state.EndpointId) && state.AutomationId is not null)
            {
                state.AutomationId = null;
                state.ScheduledPolicyId = null;
                state.ScheduledSince = null;
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            Logger.LogInformation("An endpoint disappeared while its automation was recorded; the next pass records the others");
        }
    }

    /// <summary>
    /// What Action1 should have: per client and patch policy the organization and the Action1 ids of the managed endpoints
    /// the policy applies to. Only endpoints Action1 reported in the client's own organization count; nothing at all while
    /// the license lets no endpoint be managed.
    /// </summary>
    private async Task<Dictionary<(Guid ClientId, Guid PatchPolicyId), Target>> WantedAsync(FleetoDbContext db, Guid integrationId,
        CancellationToken cancellationToken)
    {
        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        if (TierRules.EffectiveTier(EndpointTier.Managed, license) != EndpointTier.Managed)
        {
            return [];
        }

        var effective = EffectivePolicies.Query(db);
        var rows = await (from e in db.Endpoints
                          join ep in effective on e.Id equals ep.EndpointId
                          join ps in db.EndpointPatchStates on e.Id equals ps.EndpointId
                          join m in db.IntegrationMappings on e.ClientId equals m.ClientId
                          where m.IntegrationId == integrationId && e.Tier == EndpointTier.Managed && ep.PatchPolicyId != null &&
                                ps.ExternalEndpointId != "" &&
                                ps.ExternalTenantId == m.ExternalTenantId
                          select new { EndpointId = e.Id, e.ClientId, PatchPolicyId = ep.PatchPolicyId!.Value, m.ExternalTenantId, ps.ExternalEndpointId })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        var policyIds = rows.Select(r => r.PatchPolicyId).Distinct().ToList();
        // Only a policy patched by Action1 becomes an automation (0.9.0); a policy that changed to the Fleeto engine loses its
        // automations as a deleted one does.
        var policies = await db.PatchPolicies.AsNoTracking().Where(p => policyIds.Contains(p.Id) && p.Engine == PatchEngine.Action1)
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        return rows.Where(r => policies.ContainsKey(r.PatchPolicyId))
            .GroupBy(r => (r.ClientId, r.PatchPolicyId))
            .ToDictionary(g => g.Key, g => new Target(g.First().ExternalTenantId, policies[g.Key.PatchPolicyId],
                g.Select(r => r.ExternalEndpointId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
                [.. g.Select(r => r.EndpointId).Distinct()]));
    }

    /// <summary>
    /// Reads the automations of each mapped organization once per <see cref="ReadInterval"/>, right after Fleeto wrote one
    /// of them, and shortly after one was planned to run: an automation of Fleeto that is gone is created again on the next
    /// pass, the next and last run of the others are recorded (0.6.0), and the automations Fleeto does not manage are
    /// recorded for the warning in the UI. Every organization is read and stored on its own, so one Fleeto cannot read or store does not keep
    /// the others from being read. Returns the scheduled deployments it found.
    /// </summary>
    private async Task<IReadOnlyList<PatchDeployment>> ReadOrganizationsAsync(Pass pass, CancellationToken cancellationToken)
    {
        var started = new List<PatchDeployment>();
        var now = pass.Now;
        var ran = pass.Rows.Where(r => r.NextRunAt is { } next && next + RunReadDelay <= now && (r.ReadAt is null || r.ReadAt < next + RunReadDelay))
            .Select(r => r.ExternalTenantId)
            .ToHashSet(StringComparer.Ordinal);
        var due = (await pass.Db.IntegrationMappings.AsNoTracking()
                .Where(m => m.IntegrationId == pass.Integration.Id)
                .OrderBy(m => m.OtherAutomationsReadAt != null).ThenBy(m => m.OtherAutomationsReadAt)
                .Select(m => new { m.Id, m.ExternalTenantId, m.OtherAutomationsReadAt })
                .ToListAsync(cancellationToken))
            .Where(m => StoredTimes.IsDue(m.OtherAutomationsReadAt, ReadInterval, now) || pass.Written.Contains(m.ExternalTenantId) || ran.Contains(m.ExternalTenantId))
            .Where(m => !_leftAlone.TryGetValue(m.ExternalTenantId, out var until) || now >= until || StoredTimes.IsInFuture(until, now + ReadInterval))
            .ToList();
        foreach (var mapping in due)
        {
            if (pass.Failures.Stop || !pass.Spend())
            {
                break;
            }

            try
            {
                if (await ReadOrganizationAsync(pass, mapping.Id, mapping.ExternalTenantId, started, cancellationToken))
                {
                    _leftAlone.Remove(mapping.ExternalTenantId);
                }
                else
                {
                    _leftAlone[mapping.ExternalTenantId] = now + FailedReadRetry;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.LogError(ex, "The automations of Action1 organization {Organization} could not be stored; Fleeto reads it again after {Retry}",
                    mapping.ExternalTenantId, ReadInterval);
                _leftAlone[mapping.ExternalTenantId] = now + ReadInterval;
            }
        }

        return started;
    }

    /// <summary>Reads one organization and stores what it says. False when Action1 did not answer and it is tried again soon.</summary>
    private async Task<bool> ReadOrganizationAsync(Pass pass, Guid mappingId, string tenantId, List<PatchDeployment> started, CancellationToken cancellationToken)
    {
        var now = pass.Now;
        await using var db = _dbFactory.CreateSystem();
        var listed = await pass.Client.ListAutomationsAsync(tenantId, cancellationToken);
        pass.Failures.Record(listed.Ok, listed.Permanent);
        var mapping = await db.IntegrationMappings.SingleOrDefaultAsync(m => m.Id == mappingId && m.ExternalTenantId == tenantId, cancellationToken);
        if (mapping is null)
        {
            return true;
        }

        if (!listed.Ok)
        {
            Logger.LogWarning("Could not read the automations of Action1 organization {Organization}: {Message}", tenantId, listed.Message);
            if (listed.Permanent)
            {
                mapping.OtherAutomationsReadAt = now;
                await db.SaveChangesAsync(cancellationToken);
            }

            return listed.Permanent;
        }

        var ours = await db.IntegrationAutomations
            .Where(r => r.IntegrationId == pass.Integration.Id && r.ExternalTenantId == tenantId && r.ExternalAutomationId != null).ToListAsync(cancellationToken);
        var present = listed.Value!.GroupBy(a => a.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ourIds = ours.Select(r => r.ExternalAutomationId).ToHashSet(StringComparer.Ordinal);
        // An automation that names no last run of its own: its round is looked up in the runs of the organization, read once.
        IReadOnlyList<Action1AutomationRun>? runs = null;
        if (ours.Any(r => present.TryGetValue(r.ExternalAutomationId!, out var a) && ScheduledDeployments.NeedsRuns(a)) && pass.Spend())
        {
            var listedRuns = await pass.Client.ListAutomationRunsAsync(tenantId, cancellationToken);
            pass.Failures.Record(listedRuns.Ok, listedRuns.Permanent);
            if (listedRuns.Ok)
            {
                runs = listedRuns.Value;
            }
            else
            {
                Logger.LogWarning("Could not read the automation runs of Action1 organization {Organization}: {Message}", tenantId, listedRuns.Message);
            }
        }

        // One that is not in a list Fleeto could read only in part, or that was made moments ago, is not gone: creating it again would
        // patch the same endpoints twice.
        var complete = !listed.Partial && listed.Value!.Count < Action1Api.MaxPages * Action1Api.PageSize;
        var found = new List<PatchDeployment>();
        foreach (var row in ours)
        {
            if (!present.TryGetValue(row.ExternalAutomationId!, out var info))
            {
                if (!complete || !StoredTimes.IsDue(row.SyncedAt, LookupInterval, now))
                {
                    continue;
                }

                row.ExternalAutomationId = null;
                row.NextRunAt = null;
                row.UpdatedAt = now;
                continue;
            }

            if (runs is not null)
            {
                var withRun = ScheduledDeployments.WithRun(info, runs, now);
                if (ScheduledDeployments.NeedsRuns(withRun) && info.LastRunAt is not null)
                {
                    // Action1 says it ran but names the run nowhere Fleeto looks: say what it did send, so the next fix is not a guess.
                    Logger.LogWarning(
                        "Automation {Automation} last ran at {LastRun} but Fleeto found no run of it among {Runs} runs of organization {Organization}",
                        info.Id, info.LastRunAt, runs.Count, tenantId);
                }

                info = withRun;
            }

            if (await ScheduledDeployments.RecordAsync(db, row, info, now, cancellationToken) is { } deployment)
            {
                found.Add(deployment);
            }
        }

        mapping.OtherAutomationsJson = OtherAutomation.Serialize(listed.Value!.Where(a => !ourIds.Contains(a.Id))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => new OtherAutomation(a.Name, a.Settings)));
        mapping.OtherAutomationsReadAt = now;
        await db.SaveChangesAsync(cancellationToken);
        started.AddRange(found);
        return true;
    }

    /// <summary>What a failed call says on the patch policy: the product's own words, with the next step for a refusal.</summary>
    private static string Reason(IntegrationResult result) => result.Permanent
        ? $"{result.Message} Check that the role of the Action1 API credentials may manage automations."
        : string.IsNullOrEmpty(result.Message) ? "Action1 did not answer." : result.Message;

    private const string UnknownOutcome =
        "Action1 did not say whether it created the automation. Fleeto looks for it before it tries again, so it never runs twice.";

    /// <summary>Keeps why a call failed on the row, where the patch policy and Settings show it.</summary>
    private async Task FailedAsync(Pass pass, IntegrationAutomation row, string reason, CancellationToken cancellationToken)
    {
        (row.LastError, row.UpdatedAt) = (SafeText.Cut(reason, 1000), pass.Now);
        Logger.LogWarning("The automation of patch policy {PatchPolicyId} for client {ClientId} is not in step: {Message}", row.PatchPolicyId,
            row.ClientId, reason);
        await pass.Db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>What Fleeto sends, hashed: a new hash means the automation in Action1 is out of step.</summary>
    internal static string Hash(Action1Automation automation) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(automation.ToJson().ToJsonString())));

    private sealed record Target(string TenantId, PatchPolicy Policy, IReadOnlyList<string> EndpointIds, IReadOnlyList<Guid> FleetoEndpointIds);

    /// <summary>What one pass works with, and the requests it may still make.</summary>
    private sealed class Pass(FleetoDbContext db, Action1Client client, Integration integration, DateTime now)
    {
        private int _work;

        public FleetoDbContext Db { get; } = db;
        public Action1Client Client { get; } = client;
        public Integration Integration { get; } = integration;
        public DateTime Now { get; } = now;
        public List<IntegrationAutomation> Rows { get; } = [];

        /// <summary>The organizations an automation was written in: they are read again in the same pass.</summary>
        public HashSet<string> Written { get; } = new(StringComparer.Ordinal);

        public PassFailures Failures { get; } = new();

        public bool Spend() => ++_work <= MaxWorkPerPass;
    }
}
