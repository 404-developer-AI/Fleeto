using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Hands the deployments a technician started to the patch management product and follows them (0.4.0 step 3).
///
/// Web writes what was asked for and can do nothing else: it has no outbound access, and no rights to change a deployment
/// row afterwards. Everything an endpoint state says therefore comes from the product, through this service. A deployment
/// the product refuses is failed with its own message; one it accepts is polled every
/// <see cref="PatchRules.PollInterval"/> until every endpoint has an answer, and abandoned after
/// <see cref="PatchRules.FollowFor"/> rather than kept open forever.
/// </summary>
public sealed class PatchDeploymentService : WorkerLoop
{
    /// <summary>
    /// Deployments handled in one pass. Action1 counts every call against one budget for the whole instance, so a pile of
    /// open deployments waits its turn instead of spending what the patch sync needs.
    /// </summary>
    public const int MaxCallsPerPass = 10;

    /// <summary>
    /// Endpoint histories read in one pass (0.6.0). A history is read when the state of its endpoint changed and, while it
    /// runs, every <see cref="StepsRefresh"/>; the rest waits for the next pass rather than spending the budget of the sync.
    /// </summary>
    public const int MaxStepReadsPerPass = 10;

    public static readonly TimeSpan StepsRefresh = TimeSpan.FromMinutes(5);

    /// <summary>The longest a history that could not be read waits; the first time it waits <see cref="StepsRefresh"/>, then twice as long each time.</summary>
    public static readonly TimeSpan MaxStepsWait = TimeSpan.FromHours(1);

    /// <summary>
    /// How long Fleeto looks for a deployment Action1 may have taken without saying so (0.9.1). Action1 lists a run within seconds of
    /// starting it; one that is not there after this long gets the honest answer that nobody knows.
    /// </summary>
    public static readonly TimeSpan LookupFor = TimeSpan.FromMinutes(10);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly Action1ClientFactory _clients;
    private readonly AlertNotificationService _notifier;
    private readonly LicenseService _licenses;

    /// <summary>For reading histories, which nobody waits for: while Action1 does not answer they pause and leave the requests to the rest.</summary>
    private readonly CircuitBreaker _historyBreaker;

    /// <summary>Histories that could not be read: how often in a row, and until when they wait. Forgotten at a restart.</summary>
    private readonly Dictionary<Guid, (int Failures, DateTime Until)> _historyWaits = [];
    private IDisposable? _subscription;

    public PatchDeploymentService(IFleetoDbContextFactory dbFactory, INotificationBus bus, Action1ClientFactory clients,
        AlertNotificationService notifier, LicenseService licenses, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<PatchDeploymentService> logger)
        : base("patch-deployments", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _clients = clients;
        _notifier = notifier;
        _licenses = licenses;
        _historyBreaker = new CircuitBreaker(failureThreshold: 3, pause: TimeSpan.FromMinutes(15), time);
    }

    protected override TimeSpan Interval => PatchRules.PollInterval;

    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(15);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.PatchDeployments, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override Task<bool> RunOnceAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

    /// <summary>One pass over every open deployment. Returns true when work is left that this pass could not do.</summary>
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var open = await db.PatchDeployments
            .Include(d => d.Targets)
            .Include(d => d.Updates)
            // A deployment by Fleeto (0.9.0) is followed from its jobs by FleetoDeploymentService, never handed to Action1.
            .Where(d => d.Engine == PatchEngine.Action1 && (d.State == PatchDeploymentState.Requested || d.State == PatchDeploymentState.Running))
            // What waited longest since its last call goes first, and what was never sent before all: a pile of deployments that stay open for
            // a day never keeps a newer one from starting.
            .OrderBy(d => d.PolledAt != null).ThenBy(d => d.PolledAt).ThenBy(d => d.State == PatchDeploymentState.Requested ? 0 : 1).ThenBy(d => d.RequestedAt)
            .ToListAsync(cancellationToken);
        if (open.Count == 0 && !await StepsDue(db, Time.GetUtcNow().UtcDateTime).AnyAsync(cancellationToken))
        {
            return false;
        }

        var now = Time.GetUtcNow().UtcDateTime;
        var integration = await db.Integrations.AsNoTracking().Include(i => i.Mappings)
            .SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        var license = await _licenses.GetStatusAsync(cancellationToken);

        // Without a working integration or the managed tier nothing can be deployed, and leaving the deployment open
        // would say it is still running. The technician is told why instead.
        var blocked = integration is null || !integration.Enabled
            ? "Patch management is not connected. Check Settings, Integrations."
            : !license.AllowsManaged
                ? "The license of this instance no longer allows managed endpoints, so nothing was deployed."
                : null;
        if (blocked is not null)
        {
            foreach (var deployment in open)
            {
                if (OutcomeUnknown(deployment))
                {
                    EndUnknown(db, deployment, now);
                    continue;
                }

                End(deployment, PatchDeploymentState.Failed, blocked, now);
                Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
            }

            await SaveAsync(db, open, cancellationToken);
            return false;
        }

        using var client = _clients.TryCreate(integration!);
        if (client is null)
        {
            // The credentials cannot be read. Retrying every minute does not help, but failing a deployment an admin can
            // still rescue by entering them again would be premature; it waits until Fleeto gives up following it.
            Logger.LogWarning("The Action1 credentials could not be read; {Count} deployment(s) wait", open.Count);
            foreach (var deployment in open.Where(d => Expired(d, now)))
            {
                if (OutcomeUnknown(deployment))
                {
                    EndUnknown(db, deployment, now);
                    continue;
                }

                End(deployment, PatchDeploymentState.Failed,
                    "The Action1 credentials could not be read, so the deployment never started. Enter them again in Settings, Integrations.", now);
                Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
            }

            await SaveAsync(db, open, cancellationToken);
            return false;
        }

        var calls = 0;
        var more = false;
        var failures = new PassFailures();
        var scheduled = new HashSet<Guid>();
        foreach (var deployment in open)
        {
            var mapping = integration!.Mappings.FirstOrDefault(m => m.ClientId == deployment.ClientId);
            if (mapping is null || mapping.ExternalTenantId != deployment.ExternalTenantId)
            {
                if (OutcomeUnknown(deployment))
                {
                    EndUnknown(db, deployment, now);
                }
                else
                {
                    End(deployment, PatchDeploymentState.Failed,
                        "The client is no longer mapped to the Action1 organization of this deployment. Check the mapping in Settings, Integrations.",
                        now);
                    Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
                }

                await StoreAsync(db, integration.Id, deployment, cancellationToken);
                continue;
            }

            // A request the product could not take yet carries PolledAt too, and waits as long as a running one.
            if (!StoredTimes.IsDue(deployment.PolledAt, PatchRules.PollInterval, now))
            {
                continue;
            }

            if (deployment.State == PatchDeploymentState.Requested && !OutcomeUnknown(deployment) &&
                await MayNotStartAsync(db, deployment, license, now, cancellationToken))
            {
                await StoreAsync(db, integration.Id, deployment, cancellationToken);
                continue;
            }

            if (calls++ >= MaxCallsPerPass)
            {
                more = true;
                break;
            }

            await (OutcomeUnknown(deployment) ? LookUpAsync(db, client, deployment, failures, now, cancellationToken)
                : deployment.State == PatchDeploymentState.Requested ? StartAsync(db, client, deployment, failures, now, cancellationToken)
                : PollAsync(db, client, deployment, failures, now, cancellationToken));
            // Stored at once and also when Fleeto is stopping: what Action1 just said, such as the id it gave, is known only here.
            await StoreAsync(db, integration.Id, deployment, CancellationToken.None);
            if (deployment.Scope == PatchDeploymentScope.PatchPolicy)
            {
                scheduled.UnionWith(deployment.Targets.Where(t => t.UpdatedAt == now).Select(t => t.EndpointId));
            }

            if (failures.Stop)
            {
                // Action1 does not answer: the others wait for the next pass instead of one timeout each.
                more = false;
                break;
            }
        }

        await EvaluateScheduledAsync(db, scheduled, now, cancellationToken);
        return (!failures.Stop && await ReadStepsAsync(db, client, now, cancellationToken)) || more;
    }

    /// <summary>
    /// Stores one deployment and announces it when it changed. One that ended changes what its endpoints are missing, so the patch state is
    /// read again instead of showing for up to four hours what a technician has just installed.
    /// </summary>
    private async Task StoreAsync(FleetoDbContext db, Guid integrationId, PatchDeployment deployment, CancellationToken cancellationToken)
    {
        try
        {
            await SaveAsync(db, [deployment], cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Its client was deleted meanwhile. What this pass wanted to store about it goes, so the other deployments still can be stored.
            Logger.LogInformation("Deployment {DeploymentId} disappeared while Fleeto followed it", deployment.Id);
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
            {
                entry.State = EntityState.Detached;
            }

            return;
        }

        if (!deployment.IsOpen)
        {
            await db.Integrations.Where(i => i.Id == integrationId)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.PatchSyncedAt, (DateTime?)null), cancellationToken);
        }
    }

    /// <summary>True when Action1 may have taken the deployment while Fleeto does not know under which id: it is looked up, never sent again.</summary>
    private static bool OutcomeUnknown(PatchDeployment deployment) =>
        deployment is { State: PatchDeploymentState.Requested, StartAttemptedAt: not null, ExternalDeploymentId.Length: 0 };

    private static void EndUnknown(FleetoDbContext db, PatchDeployment deployment, DateTime now)
    {
        End(deployment, PatchDeploymentState.Abandoned,
            "Action1 did not say whether it took this deployment, and Fleeto did not find it there. It may have installed the updates. Check the automation " +
            "history in the Action1 console before you start it again.", now);
        Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
    }

    /// <summary>
    /// Gives the scheduled patching checks of the endpoints whose scheduled deployment changed their result (0.6.0), so a
    /// round that succeeded clears its alert at once and one that failed counts from the right day.
    /// </summary>
    private async Task EvaluateScheduledAsync(FleetoDbContext db, IReadOnlyCollection<Guid> endpointIds, DateTime now,
        CancellationToken cancellationToken)
    {
        var (written, transitions) = await ScheduledPatchingChecks.EvaluateAsync(db, endpointIds, now, cancellationToken);
        if (written.Count == 0 && transitions.Count == 0)
        {
            return;
        }

        await PatchStateWriter.SaveWithNotificationsAsync(db, _notifier, transitions, cancellationToken);
        await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId), cancellationToken);
        foreach (var endpointId in written)
        {
            await _bus.PublishAsync(NotificationChannels.CheckResults, endpointId.ToString(), cancellationToken);
        }
    }

    /// <summary>
    /// True when Fleeto stops following a deployment: after its own follow window (a scheduled one, by the retry window of
    /// its patch policy), or <see cref="PatchRules.FollowFor"/> after it started. One that started in the future did so while the clock ran
    /// ahead: its window says nothing, and it would be followed until that date.
    /// </summary>
    internal static bool Expired(PatchDeployment deployment, DateTime now) =>
        StoredTimes.IsInFuture(deployment.StartedAt ?? deployment.RequestedAt, now) || (deployment.FollowUntil is { } until
            ? now > until
            : now - (deployment.StartedAt ?? deployment.RequestedAt) > PatchRules.FollowFor);

    /// <summary>
    /// The endpoints of deployments of the last two days whose history is worth reading: never read since the state last
    /// changed (a change clears <see cref="PatchDeploymentTarget.StepsReadAt"/>), or running and read longer than
    /// <see cref="StepsRefresh"/> ago. An endpoint that is still pending has nothing to tell yet.
    /// </summary>
    private static IQueryable<PatchDeploymentTarget> StepsDue(FleetoDbContext db, DateTime now)
    {
        var since = now - 2 * TimeSpan.FromHours(PatchPolicyRules.MaxRetryHours + 1);
        var stale = now - StepsRefresh;
        return db.PatchDeploymentTargets
            .Where(t => t.State != PatchDeploymentTargetState.Pending && t.ExternalEndpointId != string.Empty)
            .Where(t => db.PatchDeployments.Any(d => d.Id == t.DeploymentId && d.ExternalDeploymentId != string.Empty && d.RequestedAt > since))
            .Where(t => t.StepsReadAt == null || (t.State == PatchDeploymentTargetState.Running && t.StepsReadAt < stale));
    }

    /// <summary>
    /// Reads what Action1 logged per endpoint (0.6.0), the lines of its "Automation History", and replaces what Fleeto kept.
    /// Runs after the states of this pass are saved, so it sees them. One that cannot be read waits longer each time, and while Action1 does
    /// not answer all of them pause (0.9.1): the requests belong to the patch state and the deployments first. Returns true when more
    /// histories wait that Fleeto can read now.
    /// </summary>
    private async Task<bool> ReadStepsAsync(FleetoDbContext db, Action1Client client, DateTime now, CancellationToken cancellationToken)
    {
        if (_historyBreaker.IsOpen)
        {
            return false;
        }

        foreach (var (id, wait) in _historyWaits.ToList())
        {
            // Kept a while after its wait, so the next failure waits longer; a history nobody asks for any more is forgotten.
            if (now - wait.Until > 2 * MaxStepsWait || StoredTimes.IsInFuture(wait.Until, now + MaxStepsWait))
            {
                _historyWaits.Remove(id);
            }
        }

        var waiting = _historyWaits.Where(w => w.Value.Until > now).Select(w => w.Key).ToList();
        var due = await StepsDue(db, now)
            .Where(t => !waiting.Contains(t.Id))
            .OrderByDescending(t => t.UpdatedAt)
            .Take(MaxStepReadsPerPass + 1)
            .Select(t => new
            {
                t.Id, t.DeploymentId, t.EndpointId, t.ExternalEndpointId,
                Deployment = db.PatchDeployments.Where(d => d.Id == t.DeploymentId)
                    .Select(d => new { d.ExternalTenantId, d.ExternalDeploymentId }).First()
            })
            .ToListAsync(cancellationToken);
        var failures = new PassFailures();
        var touched = new HashSet<Guid>();
        foreach (var item in due.Take(MaxStepReadsPerPass))
        {
            var result = await client.ListDeploymentStepsAsync(item.Deployment.ExternalTenantId, item.Deployment.ExternalDeploymentId,
                item.ExternalEndpointId, cancellationToken);
            failures.Record(result.Ok, result.Permanent);
            if (!result.Ok)
            {
                Logger.LogInformation("The Action1 history of endpoint {EndpointId} in deployment {DeploymentId} could not be read: {Message}",
                    item.EndpointId, item.DeploymentId, result.Message);
                if (result.Permanent)
                {
                    // Asking again changes nothing; the next change of state tries once more.
                    await db.PatchDeploymentTargets.Where(t => t.Id == item.Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.StepsReadAt, now), cancellationToken);
                    continue;
                }

                HistoryWaits(item.Id, now);
                if (failures.Stop)
                {
                    break;
                }

                continue;
            }

            try
            {
                await StoreStepsAsync(item.Id, result.Value ?? [], now, cancellationToken);
                _historyWaits.Remove(item.Id);
                touched.Add(item.DeploymentId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.LogError(ex, "The Action1 history of endpoint {EndpointId} in deployment {DeploymentId} could not be stored", item.EndpointId, item.DeploymentId);
                HistoryWaits(item.Id, now);
            }
        }

        if (failures.RecordOn(_historyBreaker))
        {
            Logger.LogWarning("Reading histories from Action1 failed repeatedly; pausing until {OpenUntil}", _historyBreaker.OpenUntil);
        }

        foreach (var deploymentId in touched)
        {
            await _bus.PublishAsync(NotificationChannels.PatchDeployments, deploymentId.ToString(), cancellationToken);
        }

        return due.Count > MaxStepReadsPerPass && !failures.Stop && touched.Count > 0;
    }

    private void HistoryWaits(Guid targetId, DateTime now)
    {
        var failed = _historyWaits.GetValueOrDefault(targetId).Failures;
        var wait = StepsRefresh * (1 << Math.Min(failed, 10));
        _historyWaits[targetId] = (failed + 1, now + (wait < MaxStepsWait ? wait : MaxStepsWait));
    }

    /// <summary>Old lines and new lines swap in one transaction, so a reader never sees half a history.</summary>
    private async Task StoreStepsAsync(Guid targetId, IReadOnlyList<Action1DeploymentStep> steps, DateTime now, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var target = await db.PatchDeploymentTargets.SingleOrDefaultAsync(t => t.Id == targetId, cancellationToken);
        if (target is null)
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.PatchDeploymentSteps.Where(s => s.TargetId == targetId).ExecuteDeleteAsync(cancellationToken);
        var position = 0;
        foreach (var step in steps.Take(500))
        {
            db.PatchDeploymentSteps.Add(new PatchDeploymentStep
            {
                Id = Guid.NewGuid(),
                TargetId = target.Id,
                ClientId = target.ClientId,
                Position = position++,
                Time = step.Time,
                Operation = step.Operation,
                Status = step.Status,
                Details = step.Details
            });
        }

        target.StepsReadAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Judges a deployment again right before it is handed over, as fleeto-signer does for a job: it can have waited for hours. The user who
    /// asked must still have the permission and each endpoint in its groups, the endpoint must still be managed, and it is not started a day
    /// late. An endpoint that no longer passes ends with its reason; true when none is left and the deployment ended.
    /// </summary>
    private async Task<bool> MayNotStartAsync(FleetoDbContext db, PatchDeployment deployment, LicenseStatus license, DateTime now,
        CancellationToken cancellationToken)
    {
        string? problem = null;
        if (Expired(deployment, now))
        {
            problem = "Action1 could not take this deployment within a day, so nothing was installed. Start it again.";
        }
        else if (!await ScriptCheckResolver.UserHasPermissionAsync(db, deployment.RequestedByUserId, Permissions.PatchesDeploy, cancellationToken))
        {
            problem = "The user who started this deployment may no longer deploy updates, so nothing was installed.";
        }

        if (problem is null)
        {
            var ids = deployment.Targets.Select(t => t.EndpointId).ToList();
            var endpoints = await db.Endpoints.AsNoTracking().Where(e => ids.Contains(e.Id) && e.ClientId == deployment.ClientId)
                .Select(e => new { e.Id, e.SiteId, e.Tier }).ToDictionaryAsync(e => e.Id, cancellationToken);
            foreach (var target in deployment.Targets.Where(t => t.State == PatchDeploymentTargetState.Pending))
            {
                var endpoint = endpoints.GetValueOrDefault(target.EndpointId);
                var refusal = endpoint is null
                    ? "The endpoint no longer belongs to this client, so nothing was installed on it."
                    : TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed
                        ? "The endpoint is no longer managed, so nothing was installed on it."
                    : !await UserAccessResolver.MayReachAsync(db, deployment.RequestedByUserId, deployment.ClientId, endpoint.SiteId, endpoint.Id, cancellationToken)
                        ? "The user who started this deployment no longer has access to this endpoint, so nothing was installed on it."
                        : null;
                if (refusal is not null)
                {
                    (target.State, target.Message, target.UpdatedAt) = (PatchDeploymentTargetState.Failed, refusal, now);
                }
            }

            if (deployment.Targets.Any(t => t.State == PatchDeploymentTargetState.Pending))
            {
                return false;
            }

            problem = deployment.Targets.FirstOrDefault()?.Message ?? "None of the endpoints can take this deployment any more, so nothing was installed.";
        }

        End(deployment, PatchDeploymentState.Failed, problem, now);
        Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
        return true;
    }

    /// <summary>
    /// Hands one deployment to the product, once. The attempt is stored before the request: when the answer is lost, or Fleeto stops at that
    /// moment, the next pass looks the deployment up instead of installing everything a second time.
    /// </summary>
    private async Task StartAsync(FleetoDbContext db, Action1Client client, PatchDeployment deployment, PassFailures failures, DateTime now,
        CancellationToken cancellationToken)
    {
        var endpointIds = deployment.Targets.Where(t => t.State == PatchDeploymentTargetState.Pending)
            .Select(t => t.ExternalEndpointId).Where(id => id.Length > 0).Distinct().ToList();
        if (endpointIds.Count == 0)
        {
            End(deployment, PatchDeploymentState.Failed, "None of the endpoints is known to Action1 any more, so nothing was deployed.", now);
            Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
            return;
        }

        var packages = deployment.Scope == PatchDeploymentScope.Specified
            ? deployment.Updates.Select(u => new Action1Package(u.ExternalUpdateId, u.Version)).ToList()
            : [];
        var summary = deployment.Scope == PatchDeploymentScope.Specified
            ? $"{Count(deployment.Updates.Count, "update")} on {Count(endpointIds.Count, "endpoint")}"
            : $"Every missing update on {Count(endpointIds.Count, "endpoint")}";
        var request = new Action1Deployment(
            $"Fleeto {deployment.RequestedAt:yyyy-MM-dd HH:mm} UTC ({Mark(deployment)})",
            summary,
            endpointIds,
            packages,
            deployment.AutoReboot,
            PatchRules.RebootMessage,
            PatchRules.RebootTimeoutMinutes,
            PatchRules.RetryMinutes);

        deployment.StartAttemptedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        var result = await client.StartDeploymentAsync(deployment.ExternalTenantId, request, cancellationToken);
        failures.Record(result.Ok, result.Permanent);
        if (result is { Ok: true, Value: { Length: > 0 } externalId })
        {
            Accepted(db, deployment, externalId, now, now);
            return;
        }

        if (result.OutcomeUnknown)
        {
            deployment.StatusMessage = "Action1 did not say whether it took this deployment. Fleeto looks for it and does not start it a second time.";
            deployment.PolledAt = now;
            Logger.LogWarning("Action1 did not say whether it took deployment {DeploymentId}: {Message}", deployment.Id, result.Message);
            return;
        }

        deployment.StartAttemptedAt = null;
        if (result.Permanent || Expired(deployment, now))
        {
            End(deployment, PatchDeploymentState.Failed, result.Message, now);
            Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
            return;
        }

        // Temporary: the product may take it in the next pass, and the technician sees why it has not started yet.
        deployment.StatusMessage = Cut(result.Message, 1000);
        deployment.PolledAt = now;
    }

    /// <summary>How the id of a deployment is written in the name Fleeto gives it in Action1, where <see cref="LookUpAsync"/> finds it again.</summary>
    internal static string Mark(PatchDeployment deployment) => deployment.Id.ToString("N");

    private void Accepted(FleetoDbContext db, PatchDeployment deployment, string externalId, DateTime startedAt, DateTime now)
    {
        deployment.ExternalDeploymentId = externalId;
        deployment.State = PatchDeploymentState.Running;
        deployment.StartedAt = startedAt;
        deployment.PolledAt = now;
        deployment.StatusMessage = null;
        Audit(db, deployment, AuditActions.PatchDeploymentAccepted, now);
        Logger.LogInformation("Deployment {DeploymentId} accepted by Action1 as {ExternalId} for {Endpoints} endpoint(s)",
            deployment.Id, deployment.ExternalDeploymentId, deployment.Targets.Count(t => t.State == PatchDeploymentTargetState.Pending));
    }

    /// <summary>
    /// Looks for a deployment Action1 may have taken among the runs of its organization, by the id Fleeto put in its name, and follows it from
    /// there. One that is not found within <see cref="LookupFor"/> ends with the outcome unknown; it is never sent a second time.
    /// </summary>
    private async Task LookUpAsync(FleetoDbContext db, Action1Client client, PatchDeployment deployment, PassFailures failures, DateTime now,
        CancellationToken cancellationToken)
    {
        var attempted = deployment.StartAttemptedAt!.Value;
        deployment.PolledAt = now;
        var runs = await client.ListAutomationRunsAsync(deployment.ExternalTenantId, cancellationToken);
        failures.Record(runs.Ok, runs.Permanent);
        if (runs.Ok && runs.Value!.FirstOrDefault(r => r.Carries(Mark(deployment))) is { } run)
        {
            Accepted(db, deployment, run.Id, attempted, now);
            return;
        }

        // While Action1 cannot be asked there is still something to find out, for as long as a deployment is followed.
        if (runs.Ok ? StoredTimes.IsDue(attempted, LookupFor, now) : Expired(deployment, now))
        {
            EndUnknown(db, deployment, now);
        }
    }

    /// <summary>Reads what the product says about a running deployment.</summary>
    private async Task PollAsync(FleetoDbContext db, Action1Client client, PatchDeployment deployment, PassFailures failures, DateTime now,
        CancellationToken cancellationToken)
    {
        deployment.PolledAt = now;
        var result = await client.ListDeploymentResultsAsync(deployment.ExternalTenantId, deployment.ExternalDeploymentId, cancellationToken);
        failures.Record(result.Ok, result.Permanent);
        if (!result.Ok)
        {
            deployment.StatusMessage = Cut(result.Message, 1000);
            if (!result.Permanent && !Expired(deployment, now))
            {
                return;
            }

            // Either the product will never answer about this deployment, or it has had long enough. What each endpoint
            // did is unknown from here, and the rows say exactly that.
            End(deployment, PatchDeploymentState.Abandoned,
                $"Fleeto stopped following this deployment: {result.Message} Check it in the Action1 console.", now);
            Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
            return;
        }

        deployment.StatusMessage = null;
        var byEndpoint = (result.Value ?? [])
            .GroupBy(r => r.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        foreach (var target in deployment.Targets)
        {
            if (!byEndpoint.TryGetValue(target.ExternalEndpointId, out var reported) || reported.State == target.State)
            {
                continue;
            }

            if (reported.State == PatchDeploymentTargetState.Unknown)
            {
                Logger.LogInformation("Action1 reports status {Status} for endpoint {EndpointId}, which Fleeto does not know",
                    reported.Status, target.EndpointId);
            }

            target.State = reported.State;
            target.Message = reported.State is PatchDeploymentTargetState.Failed or PatchDeploymentTargetState.Unknown
                ? Cut(reported.Status, 1000)
                : null;
            target.UpdatedAt = now;
            target.StepsReadAt = null;
        }

        if (deployment.Targets.All(t => t.State is PatchDeploymentTargetState.Succeeded or PatchDeploymentTargetState.Failed))
        {
            End(deployment, PatchDeploymentState.Completed, null, now);
            Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
            return;
        }

        if (Expired(deployment, now))
        {
            End(deployment, PatchDeploymentState.Abandoned,
                deployment.FollowUntil is null
                    ? "Action1 did not finish this deployment within a day, so Fleeto stopped following it. Check it in the Action1 console."
                    : "Action1 did not finish this deployment within the retry window of its patch policy, so Fleeto stopped following it. Check it in the Action1 console.",
                now);
            Audit(db, deployment, AuditActions.PatchDeploymentEnded, now);
        }
    }

    /// <summary>Closes a deployment and gives every endpoint without an answer the only honest state there is.</summary>
    private static void End(PatchDeployment deployment, PatchDeploymentState state, string? message, DateTime now)
    {
        deployment.State = state;
        deployment.StatusMessage = message is null ? null : Cut(message, 1000);
        deployment.CompletedAt = now;
        deployment.PolledAt = now;
        foreach (var target in deployment.Targets.Where(t => t.State is PatchDeploymentTargetState.Pending or PatchDeploymentTargetState.Running))
        {
            target.State = state == PatchDeploymentState.Failed ? PatchDeploymentTargetState.Failed : PatchDeploymentTargetState.Unknown;
            target.Message = message is null ? null : Cut(message, 1000);
            target.UpdatedAt = now;
            target.StepsReadAt = null;
        }
    }

    private static void Audit(FleetoDbContext db, PatchDeployment deployment, string action, DateTime now) =>
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(action, "PatchDeployment", deployment.Id.ToString(), deployment.ClientId,
            AuditActorType.System, "fleeto-workers", "fleeto-workers", new
            {
                State = deployment.State.ToString(),
                deployment.ExternalDeploymentId,
                deployment.StatusMessage,
                Endpoints = deployment.Targets.Count,
                Succeeded = deployment.Targets.Count(t => t.State == PatchDeploymentTargetState.Succeeded),
                Failed = deployment.Targets.Count(t => t.State == PatchDeploymentTargetState.Failed),
                RequestedBy = deployment.RequestedByName
            }), now));

    /// <summary>
    /// Saves and announces only the deployments this pass changed. This loop listens on the same channel, so announcing an
    /// untouched deployment would wake it at once, again and again, for as long as the deployment stays open.
    /// </summary>
    private async Task SaveAsync(FleetoDbContext db, IReadOnlyList<PatchDeployment> open, CancellationToken cancellationToken)
    {
        db.ChangeTracker.DetectChanges();
        var changed = open
            .Where(d => db.Entry(d).State != EntityState.Unchanged || d.Targets.Any(t => db.Entry(t).State != EntityState.Unchanged))
            .ToList();
        await db.SaveChangesAsync(cancellationToken);
        foreach (var deployment in changed)
        {
            await _bus.PublishAsync(NotificationChannels.PatchDeployments, deployment.Id.ToString(), cancellationToken);
        }
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static string Cut(string value, int max) => SafeText.Cut(value, max);
}
