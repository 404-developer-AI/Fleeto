using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Jobs;

/// <summary>
/// Runs tasks by themselves (0.6.0, decided 2026-10-14). Every pass:
/// <list type="number">
/// <item><b>Starts runs</b>: for every enabled task the occurrences of its schedule that passed, the alerts of its chosen checks
/// that opened and the endpoints switched to managed, each as a run per client with one target per endpoint the task applies to.
/// A task the workers see for the first time starts counting from now, so nothing from before it existed starts it.</item>
/// <item><b>Starts the first step</b>: a target whose turn came (the run plus its share of the random delay) gets the job of
/// the task's first step, without a user, and a signing request, unless a previous run of the task is still busy there (skipped,
/// or waiting until it ended), the endpoint can no longer run every step, or the run expired. fleeto-signer decides again.</item>
/// <item><b>Moves on</b> (0.6.0, steps): when the job of a step ended and the step passed (or may fail), the job of the next step
/// is written at once; otherwise, or after the last step, the run ends on the endpoint. A failed run opens an alert of kind Task
/// on its endpoint when the task asks for it, naming the step, and a successful one resolves it.</item>
/// <item><b>Runs a step again</b> (0.9.0): a step a user asked to run again on one endpoint of a run gets its job again in that run,
/// without a next step after it; the run is then judged on the newest job of every step, so it can still end as a success.</item>
/// </list>
/// Runs started by hand are written by web (the run names the user); this service runs their steps like any other run, and
/// fleeto-signer checks that user's permissions again for every step.
/// </summary>
public sealed class AutomationTaskService : WorkerLoop
{
    /// <summary>Jobs and outcomes handled per pass; more waiting runs the loop again at once.</summary>
    public const int BatchSize = 200;

    /// <summary>A scheduled occurrence that does not catch up still starts when the workers see it within this time.</summary>
    public static readonly TimeSpan OnTimeWindow = TimeSpan.FromMinutes(5);

    /// <summary>Alerts and managed switches are read again this far back, for rows committed after a later one was read.</summary>
    private static readonly TimeSpan EventLookback = TimeSpan.FromMinutes(2);

    /// <summary>Alerts and managed switches read at a time; a pass reads all of its window.</summary>
    internal const int EventPageSize = 500;

    public const string TaskOffReason = "The task was switched off or deleted before this endpoint's turn.";
    public const string NoLongerAppliesReason = "The task no longer applies to this endpoint.";
    public const string PreviousRunningReason = "The previous run of this task was still running on this endpoint.";
    public const string WaitedTooLongReason = "The previous run of this task was still running when this run expired.";
    public const string ExpiredReason = "The run expired before its job could start.";
    public const string RecentReason = "This task already ran on this endpoint less than 15 minutes ago.";
    public const string NoVersionReason = "The script has no version to run.";
    public const string ResolvedReason = "The task ran successfully on this endpoint.";
    public const string ResolvedTaskGoneReason = "The task was deleted or no longer opens an alert when a run fails.";
    public const string JobGoneReason = "The job of this run was deleted before it ended.";
    public const string StepsChangedReason = "The steps of the task changed during this run, so it stopped. The next run uses the task as it is now.";
    public const string SwitchedOffReason = "The task was switched off during this run, so the next step did not start.";
    public const string RetryTaskOffReason = "The task was switched off or deleted, so the step did not run again.";
    public const string RetryStepGoneReason = "The step no longer exists in the task, so it did not run again.";
    public const string RetryBusyReason = "A run of this task was busy on this endpoint, so the step did not run again. Try again when it ended.";
    public const string RetryExpiredReason = "The request to run the step again expired before it could start.";
    public const string RetryJobGoneReason = "The job of the step run again was deleted before it ended.";

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly AlertNotificationService _notifier;
    private readonly LicenseService _licenses;
    private readonly List<IDisposable> _subscriptions = [];

    public AutomationTaskService(IFleetoDbContextFactory dbFactory, INotificationBus bus, AlertNotificationService notifier, LicenseService licenses,
        WorkerHeartbeat heartbeat, TimeProvider time, ILogger<AutomationTaskService> logger)
        : base("tasks", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _notifier = notifier;
        _licenses = licenses;
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override void OnStarting()
    {
        // A changed task, a new alert and an ended job each wake the loop; the interval catches what a lost notification missed.
        foreach (var channel in new[] { NotificationChannels.Tasks, NotificationChannels.Alerts, NotificationChannels.Jobs })
        {
            _subscriptions.Add(_bus.Subscribe(channel, (_, _) =>
            {
                Wake();
                return Task.CompletedTask;
            }));
        }
    }

    protected override void OnStopping()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await StartRunsAsync(cancellationToken);
        // Runs that ended first: an endpoint where the previous run just ended is free for the next one in the same pass.
        var followed = await FollowOutcomesAsync(cancellationToken);
        var retried = await StartRetriesAsync(cancellationToken);
        var started = await StartJobsAsync(cancellationToken);
        return started >= BatchSize || followed >= BatchSize || retried >= BatchSize;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 1. Runs
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Starts the runs that are due for every enabled task. Returns the number of runs written.</summary>
    public async Task<int> StartRunsAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var tasks = await db.AutomationTasks.AsNoTracking().Where(t => t.Enabled).OrderBy(t => t.CreatedAt).ToListAsync(cancellationToken);
        var ids = tasks.Select(t => t.Id).ToList();
        // A task that is switched off forgets how far it was looked at: switched on again it counts from then, and what it missed in
        // between (its schedule, alerts, endpoints switched to managed) does not start it.
        await db.AutomationTaskStates.Where(s => !ids.Contains(s.AutomationTaskId)).ExecuteDeleteAsync(cancellationToken);
        if (tasks.Count == 0)
        {
            return 0;
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        var states = await db.AutomationTaskStates.ToDictionaryAsync(s => s.AutomationTaskId, cancellationToken);
        var plans = await TaskPlan.LoadManyAsync(db, tasks, cancellationToken);
        var written = 0;
        var touched = new HashSet<Guid>();

        foreach (var task in tasks)
        {
            try
            {
                written += await StartRunsOfAsync(db, task, plans[task.Id], states, license, now, touched, cancellationToken);
            }
            catch (Exception ex) when (IsolatedWork.IsFaultOfItem(ex))
            {
                // One task never holds up the others, of other clients too. It is tried again in the next pass.
                IsolatedWork.DropChanges(db);
                touched.Remove(task.Id);
                Logger.LogError(ex, "The runs of task {TaskId} could not be started; the other tasks go on", task.Id);
            }
        }

        foreach (var taskId in touched)
        {
            await _bus.PublishAsync(NotificationChannels.Tasks, taskId.ToString(), cancellationToken);
        }

        return written;
    }

    /// <summary>Starts the runs of one task that are due and saves them with its state. Returns the number of runs written.</summary>
    private async Task<int> StartRunsOfAsync(FleetoDbContext db, AutomationTask task, TaskPlan plan, Dictionary<Guid, AutomationTaskState> states,
        LicenseStatus license, DateTime now, HashSet<Guid> touched, CancellationToken cancellationToken)
    {
        var hash = AutomationTasks.ScheduleHash(task);
        if (!states.TryGetValue(task.Id, out var state))
        {
            // New to the workers: count from now, so nothing from before the task existed starts it.
            db.AutomationTaskStates.Add(new AutomationTaskState
            {
                AutomationTaskId = task.Id, LastOccurrenceAt = now, AlertsSeenUntil = now, ManagedSeenUntil = now, ScheduleHash = hash,
                NextOccurrenceAt = AutomationTasks.Next(task, now), UpdatedAt = now
            });
            touched.Add(task.Id);
            await db.SaveChangesAsync(cancellationToken);
            return 0;
        }

        if (state.ScheduleHash != hash)
        {
            // An edited schedule counts from the edit: the old one's occurrences no longer apply.
            state.ScheduleHash = hash;
            state.LastOccurrenceAt = now;
            state.NextOccurrenceAt = AutomationTasks.Next(task, now);
            state.UpdatedAt = now;
            touched.Add(task.Id);
        }

        if (StoredTimes.IsInFuture(state.LastOccurrenceAt ?? now, now) || StoredTimes.IsInFuture(state.AlertsSeenUntil, now) ||
            StoredTimes.IsInFuture(state.ManagedSeenUntil, now))
        {
            Logger.LogWarning("Task {TaskId} was looked at until a time in the future: the clock was wrong. It counts from now", task.Id);
            state.LastOccurrenceAt = now;
            state.AlertsSeenUntil = now;
            state.ManagedSeenUntil = now;
            state.NextOccurrenceAt = AutomationTasks.Next(task, now);
            state.UpdatedAt = now;
            touched.Add(task.Id);
        }

        var written = await StartScheduledAsync(db, task, plan, state, license, now, cancellationToken);
        written += await StartForAlertsAsync(db, task, plan, state, license, now, cancellationToken);
        written += await StartForManagedAsync(db, task, plan, state, license, now, cancellationToken);
        if (db.ChangeTracker.HasChanges())
        {
            touched.Add(task.Id);
        }

        await db.SaveChangesAsync(cancellationToken);
        return written;
    }

    private static async Task<int> StartScheduledAsync(FleetoDbContext db, AutomationTask task, TaskPlan plan, AutomationTaskState state,
        LicenseStatus license, DateTime now, CancellationToken cancellationToken)
    {
        if (task.ScheduleKind == TaskScheduleKind.None)
        {
            return 0;
        }

        var occurrences = AutomationTasks.Occurrences(task, state.LastOccurrenceAt ?? now, now);
        if (occurrences.Count == 0)
        {
            // Only a real change is written: a schedule that ended has no next occurrence, and touching its state every pass
            // would notify the tasks channel, which wakes this loop again at once (found in 0.8.0-alpha.12: a loop without rest).
            if (state.NextOccurrenceAt is null || state.NextOccurrenceAt <= now)
            {
                var next = AutomationTasks.Next(task, now);
                if (next != state.NextOccurrenceAt)
                {
                    state.NextOccurrenceAt = next;
                    state.UpdatedAt = now;
                }
            }

            return 0;
        }

        state.LastOccurrenceAt = occurrences[^1];
        state.NextOccurrenceAt = AutomationTasks.Next(task, now);
        state.UpdatedAt = now;

        // Missed occurrences (the workers were stopped) start once, as the latest; without catching up only one that is on time.
        var occurrence = occurrences[^1];
        if (!task.CatchUp && now - occurrence > OnTimeWindow)
        {
            return 0;
        }

        var endpoints = await AutomationTaskTargets.LoadAsync(db, task, plan, license, null, cancellationToken);
        return await AddRunsAsync(db, task, TaskTrigger.Schedule, occurrence, null, endpoints, state.NextOccurrenceAt, now, cancellationToken);
    }

    private static async Task<int> StartForAlertsAsync(FleetoDbContext db, AutomationTask task, TaskPlan plan, AutomationTaskState state,
        LicenseStatus license, DateTime now, CancellationToken cancellationToken)
    {
        if (task.TriggerCheckIds.Count == 0)
        {
            return 0;
        }

        var checkIds = task.TriggerCheckIds;
        var since = state.AlertsSeenUntil - EventLookback;
        // An endpoint starts the task at most once in a pass, also when its schedule just did.
        var handled = db.ChangeTracker.Entries<AutomationTaskRunTarget>().Where(e => e.Entity.AutomationTaskId == task.Id)
            .Select(e => e.Entity.EndpointId).ToHashSet();
        Dictionary<Guid, string>? names = null;
        var (seen, written) = (state.AlertsSeenUntil, 0);
        // Every alert of the window, page by page: many alerts at once, of one endpoint or with one time, never keep the task from the others.
        for (var (at, id) = (since, Guid.Empty); ;)
        {
            var (fromAt, fromId) = (at, id);
            var alerts = await db.Alerts.AsNoTracking()
                .Where(a => a.Kind == AlertKind.Check && a.CheckDefinitionId != null && checkIds.Contains(a.CheckDefinitionId.Value) &&
                            a.OpenedAt > since && a.OpenedAt <= now &&
                            (a.OpenedAt > fromAt || (a.OpenedAt == fromAt && a.Id.CompareTo(fromId) > 0)))
                .OrderBy(a => a.OpenedAt).ThenBy(a => a.Id)
                .Take(EventPageSize)
                .Select(a => new { a.Id, a.EndpointId, a.OpenedAt, CheckId = a.CheckDefinitionId!.Value })
                .ToListAsync(cancellationToken);
            if (alerts.Count > 0)
            {
                (at, id) = (alerts[^1].OpenedAt, alerts[^1].Id);
                seen = Max(seen, at);
            }

            var candidates = alerts.Where(a => !handled.Contains(a.EndpointId)).ToList();
            if (candidates.Count > 0)
            {
                // The same alert never starts the task twice, and an endpoint at most once per cooldown.
                var ids = candidates.Select(a => a.EndpointId).Distinct().ToList();
                var earliest = candidates[0].OpenedAt - AutomationTasks.CheckAlertCooldown;
                var recent = (await (
                        from t in db.AutomationTaskRunTargets
                        join r in db.AutomationTaskRuns on t.RunId equals r.Id
                        where t.AutomationTaskId == task.Id && ids.Contains(t.EndpointId) && r.Trigger == TaskTrigger.CheckAlert && r.OccurrenceAt > earliest
                        group r.OccurrenceAt by t.EndpointId into runs
                        select new { EndpointId = runs.Key, Last = runs.Max() })
                    .ToListAsync(cancellationToken)).ToDictionary(r => r.EndpointId, r => r.Last);
                var starting = candidates
                    .Where(a => !recent.TryGetValue(a.EndpointId, out var last) || last <= a.OpenedAt - AutomationTasks.CheckAlertCooldown)
                    .DistinctBy(a => a.EndpointId).ToList();
                if (starting.Count > 0)
                {
                    names ??= await db.CheckDefinitions.AsNoTracking().Where(c => checkIds.Contains(c.Id))
                        .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);
                    var endpoints = (await AutomationTaskTargets.LoadAsync(db, task, plan, license, starting.Select(a => a.EndpointId).ToList(),
                        cancellationToken)).ToDictionary(e => e.Id);
                    foreach (var alert in starting)
                    {
                        handled.Add(alert.EndpointId);
                        if (endpoints.TryGetValue(alert.EndpointId, out var endpoint))
                        {
                            written += await AddRunsAsync(db, task, TaskTrigger.CheckAlert, alert.OpenedAt, names.GetValueOrDefault(alert.CheckId),
                                [endpoint], null, now, cancellationToken);
                        }
                    }
                }
            }

            if (alerts.Count < EventPageSize)
            {
                break;
            }
        }

        // The lookback finds the same alerts again for a few passes; only a later point is a change (see StartScheduledAsync).
        if (seen != state.AlertsSeenUntil)
        {
            state.AlertsSeenUntil = seen;
            state.UpdatedAt = now;
        }

        return written;
    }

    private static async Task<int> StartForManagedAsync(FleetoDbContext db, AutomationTask task, TaskPlan plan, AutomationTaskState state,
        LicenseStatus license, DateTime now, CancellationToken cancellationToken)
    {
        if (!task.OnManaged)
        {
            return 0;
        }

        var since = state.ManagedSeenUntil - EventLookback;
        var (seen, written) = (state.ManagedSeenUntil, 0);
        // Page by page, as for alerts: a bulk switch gives more endpoints than a page the same time.
        for (var (at, id) = (since, Guid.Empty); ;)
        {
            var (fromAt, fromId) = (at, id);
            var switched = await AutomationTaskTargets.Linked(db, task).AsNoTracking()
                .Where(e => e.ManagedSince != null && e.ManagedSince > since && e.ManagedSince <= now &&
                            (e.ManagedSince > fromAt || (e.ManagedSince == fromAt && e.Id.CompareTo(fromId) > 0)))
                .OrderBy(e => e.ManagedSince).ThenBy(e => e.Id)
                .Take(EventPageSize)
                .Select(e => new { e.Id, ManagedSince = e.ManagedSince!.Value })
                .ToListAsync(cancellationToken);
            if (switched.Count > 0)
            {
                (at, id) = (switched[^1].ManagedSince, switched[^1].Id);
                seen = Max(seen, at);
                var ids = switched.Select(e => e.Id).ToList();
                var earliest = switched[0].ManagedSince;
                var started = (await (
                        from t in db.AutomationTaskRunTargets
                        join r in db.AutomationTaskRuns on t.RunId equals r.Id
                        where t.AutomationTaskId == task.Id && ids.Contains(t.EndpointId) && r.Trigger == TaskTrigger.Managed && r.OccurrenceAt >= earliest
                        select new { t.EndpointId, r.OccurrenceAt })
                    .ToListAsync(cancellationToken)).Select(r => (r.EndpointId, r.OccurrenceAt)).ToHashSet();
                var starting = switched.Where(e => !started.Contains((e.Id, e.ManagedSince))).ToList();
                if (starting.Count > 0)
                {
                    var endpoints = (await AutomationTaskTargets.LoadAsync(db, task, plan, license, starting.Select(e => e.Id).ToList(),
                        cancellationToken)).ToDictionary(e => e.Id);
                    foreach (var start in starting)
                    {
                        if (endpoints.TryGetValue(start.Id, out var endpoint))
                        {
                            written += await AddRunsAsync(db, task, TaskTrigger.Managed, start.ManagedSince, null, [endpoint], null, now,
                                cancellationToken);
                        }
                    }
                }
            }

            if (switched.Count < EventPageSize)
            {
                break;
            }
        }

        if (seen != state.ManagedSeenUntil)
        {
            state.ManagedSeenUntil = seen;
            state.UpdatedAt = now;
        }

        return written;
    }

    /// <summary>
    /// Writes one run per client with a target per endpoint. Endpoints that are not managed are left out (a task runs on managed
    /// endpoints only, and listing every agent-only endpoint in every run says nothing); one that cannot run the script is listed
    /// as skipped with the reason, so a task that never runs somewhere shows why. A scheduled occurrence runs once per client.
    /// </summary>
    private static async Task<int> AddRunsAsync(FleetoDbContext db, AutomationTask task, TaskTrigger trigger, DateTime occurrence, string? checkName,
        IReadOnlyList<TaskEndpoint> endpoints, DateTime? nextOccurrence, DateTime now, CancellationToken cancellationToken)
    {
        var written = 0;
        foreach (var client in endpoints.Where(e => e.Problem != AutomationTaskTargets.NotManagedProblem).GroupBy(e => e.ClientId))
        {
            if (trigger == TaskTrigger.Schedule && await db.AutomationTaskRuns.AnyAsync(r =>
                    r.AutomationTaskId == task.Id && r.ClientId == client.Key && r.Trigger == TaskTrigger.Schedule && r.OccurrenceAt == occurrence,
                    cancellationToken))
            {
                continue;
            }

            var run = new AutomationTaskRun
            {
                Id = Guid.NewGuid(), AutomationTaskId = task.Id, ClientId = client.Key, Trigger = trigger, OccurrenceAt = occurrence,
                InitiatedByName = Cut(AutomationTasks.AutomaticInitiatorName(task.Name, trigger), 200), CheckName = checkName, CreatedAt = now
            };
            db.AutomationTaskRuns.Add(run);
            foreach (var endpoint in client)
            {
                var due = occurrence + AutomationTasks.DelayFor(run.Id, endpoint.Id, task.RandomDelayMinutes);
                var validUntil = AutomationTasks.ValidUntil(task, trigger, due, nextOccurrence);
                db.AutomationTaskRunTargets.Add(new AutomationTaskRunTarget
                {
                    RunId = run.Id, EndpointId = endpoint.Id, ClientId = endpoint.ClientId, AutomationTaskId = task.Id, DueAt = due,
                    ValidUntil = validUntil, State = endpoint.Problem is null ? TaskTargetState.Pending : TaskTargetState.Skipped,
                    Reason = endpoint.Problem, UpdatedAt = now
                });
            }

            written++;
        }

        return written;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 2. Jobs
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the job of the first step of targets whose turn came. Returns the number of targets read, or 0 when nothing could be decided.
    /// A target that only waits for the previous run of its task is not read, so waiting targets never take the places of the others.
    /// </summary>
    public async Task<int> StartJobsAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var expiring = now + TimeSpan.FromMinutes(1);
        var targets = await db.AutomationTaskRunTargets
            .Where(t => t.State == TaskTargetState.Pending && t.DueAt <= now)
            .Where(t => t.ValidUntil <= expiring ||
                        !db.AutomationTasks.Any(a => a.Id == t.AutomationTaskId && a.Enabled && a.Overlap == TaskOverlap.Wait) ||
                        !(db.AutomationTaskRunTargets.Any(o => o.AutomationTaskId == t.AutomationTaskId && o.EndpointId == t.EndpointId && o.RunId != t.RunId &&
                                                               o.State == TaskTargetState.Started && o.FinishedAt == null && o.JobId != null) ||
                          db.Jobs.Any(j => j.TaskId == t.AutomationTaskId && j.EndpointId == t.EndpointId && j.TaskRunId != t.RunId &&
                                           (j.State == JobState.PendingSignature || j.State == JobState.Queued || j.State == JobState.Running))))
            .OrderBy(t => t.DueAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        if (targets.Count == 0)
        {
            return 0;
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        var taskIds = targets.Select(t => t.AutomationTaskId).Distinct().ToList();
        var tasks = await db.AutomationTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);
        var plans = await TaskPlan.LoadManyAsync(db, tasks.Values.ToList(), cancellationToken);
        var runIds = targets.Select(t => t.RunId).Distinct().ToList();
        var runs = await db.AutomationTaskRuns.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
        var started = new List<Job>();
        var waiting = new HashSet<AutomationTaskRunTarget>();

        foreach (var target in targets)
        {
            if (!tasks.TryGetValue(target.AutomationTaskId, out var task) || !task.Enabled || !runs.TryGetValue(target.RunId, out var run))
            {
                Skip(target, TaskOffReason);
                continue;
            }

            var plan = plans[task.Id];
            // Another run of the task is still busy on the endpoint: one of its steps runs, or the next one is about to start.
            var runId = target.RunId;
            var active = await db.AutomationTaskRunTargets.AsNoTracking()
                             .AnyAsync(t => t.AutomationTaskId == task.Id && t.EndpointId == target.EndpointId && t.RunId != runId &&
                                            t.State == TaskTargetState.Started && t.FinishedAt == null && t.JobId != null, cancellationToken) ||
                         await db.Jobs.AsNoTracking()
                             .AnyAsync(j => j.TaskId == task.Id && j.EndpointId == target.EndpointId && j.TaskRunId != runId &&
                                            (j.State == JobState.PendingSignature || j.State == JobState.Queued || j.State == JobState.Running), cancellationToken);
            if (now >= target.ValidUntil - TimeSpan.FromMinutes(1))
            {
                Skip(target, active ? WaitedTooLongReason : ExpiredReason);
                continue;
            }

            if (active)
            {
                if (task.Overlap == TaskOverlap.Skip)
                {
                    Skip(target, PreviousRunningReason);
                    continue;
                }

                // Waiting for a run that started in this pass: untouched and not published, which would wake this loop again at once.
                waiting.Add(target);
                continue;
            }

            var endpoints = await AutomationTaskTargets.LoadAsync(db, task, plan, license, [target.EndpointId], cancellationToken);
            if (endpoints.Count == 0)
            {
                Skip(target, NoLongerAppliesReason);
                continue;
            }

            if (endpoints[0].Problem is { } problem)
            {
                Skip(target, problem);
                continue;
            }

            // A run started by hand is the user's own decision; fleeto-signer checks that user again for every step.
            var since = now - AutomationTasks.AutomaticSigningInterval;
            if (run.Trigger != TaskTrigger.Manual &&
                await db.Jobs.AsNoTracking().AnyAsync(j => j.TaskId == task.Id && j.EndpointId == target.EndpointId && j.TaskRunId != runId &&
                                                           j.InitiatedByUserId == AutomationTasks.AutomaticInitiator && j.CreatedAt > since, cancellationToken))
            {
                Skip(target, RecentReason);
                continue;
            }

            var (job, reason) = await WriteStepJobAsync(db, task, plan, plan.First, run, target, Min(target.ValidUntil, now + ScriptRules.MaxValidity), now,
                cancellationToken);
            if (job is null)
            {
                Skip(target, reason!);
                continue;
            }

            started.Add(job);
        }

        var decided = targets.Where(t => !waiting.Contains(t)).ToList();
        foreach (var target in decided)
        {
            target.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var endpointId in started.Select(j => j.EndpointId).Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.Jobs, endpointId.ToString(), cancellationToken);
        }

        foreach (var taskId in decided.Select(t => t.AutomationTaskId).Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.Tasks, taskId.ToString(), cancellationToken);
        }

        return decided.Count == 0 ? 0 : targets.Count;
    }

    /// <summary>
    /// Writes the job of one step of a run on one endpoint without a user, with its signing request and audit entry, in one
    /// transaction, and points the target at it. Returns the job, or why it could not be written (a script without a version).
    /// </summary>
    private static async Task<(Job? Job, string? Reason)> WriteStepJobAsync(FleetoDbContext db, AutomationTask task, TaskPlan plan, AutomationTaskStep step,
        AutomationTaskRun run, AutomationTaskRunTarget target, DateTime validUntil, DateTime now, CancellationToken cancellationToken,
        AutomationTaskStepRetry? retry = null)
    {
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = target.ClientId, EndpointId = target.EndpointId, BatchId = run.Id, TaskId = task.Id, TaskRunId = run.Id,
            // A step a build before steps knows only as the task itself has no row, and its job no step.
            TaskStepId = step.Id == Guid.Empty ? null : step.Id,
            CreatedAt = now, ValidUntil = validUntil, InitiatedByUserId = AutomationTasks.AutomaticInitiator,
            InitiatedByName = retry?.RequestedByName ?? run.InitiatedByName, TaskRetryId = retry?.Id
        };
        if (step.Kind == TaskStepKind.Restart)
        {
            // Nothing to run: fleeto-signer composes the restart and sets its wait from the step.
            job.Type = JobType.Restart;
            job.ScriptName = RestartRules.JobName;
            job.TimeoutSeconds = RestartRules.TimeoutSeconds(step.RestartWaitMinutes);
            job.MaxOutputBytes = RestartRules.MaxOutputBytes;
            job.RunAs = JobRunAs.Service;
        }
        else
        {
            var script = plan.ScriptOf(step);
            var version = script?.CurrentVersionId is { } versionId
                ? await db.ScriptVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == versionId, cancellationToken)
                : null;
            if (script is null || version is null)
            {
                return (null, script is null ? AutomationTaskTargets.ScriptGoneProblem : NoVersionReason);
            }

            job.Type = JobType.Script;
            job.ScriptId = script.Id;
            job.ScriptVersionId = version.Id;
            job.ScriptName = script.Name;
            job.ScriptVersionNumber = version.Number;
            job.Language = script.Language;
            job.ScriptSha256 = version.Sha256;
            job.TimeoutSeconds = version.TimeoutSeconds;
            // The signer sets the cap of the endpoint's policy; this is the value the job starts with.
            job.MaxOutputBytes = ScriptRules.DefaultMaxOutputBytes;
            job.RunAs = step.RunAs;
        }

        // The job first: the database lets the workers ask for a signature only for a job of theirs that already exists.
        // Part of the transaction of the pass when there is one, so the pass is saved completely or not at all.
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        db.Jobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        target.State = TaskTargetState.Started;
        target.JobId = job.Id;
        target.OutcomeHandledAt = null;
        target.UpdatedAt = now;
        if (retry is not null)
        {
            // The run is busy on the endpoint again until this job ended.
            retry.JobId = job.Id;
            target.FinishedAt = null;
            target.Outcome = null;
            target.Reason = null;
            target.HasWarning = false;
        }

        db.SigningRequests.Add(new SigningRequest
        {
            Id = Guid.NewGuid(), ClientId = job.ClientId, Kind = SigningRequestKind.Job, SubjectId = job.Id, Payload = [],
            RequestedBy = "workers:tasks", CreatedAt = now
        });
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.JobCreated, "Job", job.Id.ToString(), job.ClientId,
            AuditActorType.System, "fleeto-workers", "fleeto-workers", new
            {
                EndpointId = job.EndpointId, Task = task.Name, TaskId = task.Id, RunId = run.Id, Trigger = run.Trigger.ToString(), Step = step.Position,
                RetryId = retry?.Id, RequestedBy = retry?.RequestedByName, Type = job.Type.ToString(), job.ScriptName, job.ScriptVersionNumber, job.ScriptSha256, job.ValidUntil, RunAs = job.RunAs.ToString()
            }), now));
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return (job, null);
    }

    private static void Skip(AutomationTaskRunTarget target, string reason)
    {
        target.State = TaskTargetState.Skipped;
        target.Reason = reason;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 2b. Steps run again (0.9.0)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the job of every step a user asked to run again, in its run, or closes the request with why it could not: the task is off,
    /// the step is gone, a run of the task is busy on the endpoint, the endpoint can no longer run the task, or the request expired.
    /// Returns the number handled.
    /// </summary>
    public async Task<int> StartRetriesAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var retries = await db.AutomationTaskStepRetries.Where(r => r.HandledAt == null).OrderBy(r => r.RequestedAt).Take(BatchSize)
            .ToListAsync(cancellationToken);
        if (retries.Count == 0)
        {
            return 0;
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        var started = new List<Job>();
        foreach (var retry in retries)
        {
            retry.HandledAt = now;
            var (job, reason) = await StartRetryAsync(db, retry, license, now, cancellationToken);
            if (job is not null)
            {
                started.Add(job);
                continue;
            }

            retry.FinishedAt = now;
            retry.Reason = Cut(reason!, 500);
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var endpointId in started.Select(j => j.EndpointId).Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.Jobs, endpointId.ToString(), cancellationToken);
        }

        foreach (var taskId in retries.Select(r => r.AutomationTaskId).Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.Tasks, taskId.ToString(), cancellationToken);
        }

        return retries.Count;
    }

    private static async Task<(Job? Job, string? Reason)> StartRetryAsync(FleetoDbContext db, AutomationTaskStepRetry retry, LicenseStatus license,
        DateTime now, CancellationToken cancellationToken)
    {
        var task = await db.AutomationTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == retry.AutomationTaskId, cancellationToken);
        if (task is null || !task.Enabled)
        {
            return (null, RetryTaskOffReason);
        }

        var plan = await TaskPlan.LoadAsync(db, task, cancellationToken);
        if (plan.Steps.FirstOrDefault(s => s.Id == retry.TaskStepId) is not { } step)
        {
            return (null, RetryStepGoneReason);
        }

        var run = await db.AutomationTaskRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == retry.RunId, cancellationToken);
        var target = await db.AutomationTaskRunTargets.SingleOrDefaultAsync(t => t.RunId == retry.RunId && t.EndpointId == retry.EndpointId, cancellationToken);
        if (run is null || target is null)
        {
            return (null, RetryTaskOffReason);
        }

        if (now >= retry.RequestedAt + AutomationTasks.EventValidity - TimeSpan.FromMinutes(1))
        {
            return (null, RetryExpiredReason);
        }

        // This run must have ended here, and no other run of the task may be busy on the endpoint.
        var busy = target.FinishedAt is null ||
                   await db.AutomationTaskRunTargets.AsNoTracking()
                       .AnyAsync(t => t.AutomationTaskId == task.Id && t.EndpointId == retry.EndpointId && t.RunId != retry.RunId &&
                                      (t.State == TaskTargetState.Pending || (t.State == TaskTargetState.Started && t.FinishedAt == null && t.JobId != null)),
                           cancellationToken) ||
                   await db.Jobs.AsNoTracking()
                       .AnyAsync(j => j.TaskId == task.Id && j.EndpointId == retry.EndpointId &&
                                      (j.State == JobState.PendingSignature || j.State == JobState.Queued || j.State == JobState.Running), cancellationToken);
        if (busy)
        {
            return (null, RetryBusyReason);
        }

        var endpoints = await AutomationTaskTargets.LoadAsync(db, task, plan, license, [retry.EndpointId], cancellationToken);
        if (endpoints.Count == 0)
        {
            return (null, NoLongerAppliesReason);
        }

        if (endpoints[0].Problem is { } problem)
        {
            return (null, problem);
        }

        var validUntil = Min(retry.RequestedAt + AutomationTasks.EventValidity, now + ScriptRules.MaxValidity);
        return await WriteStepJobAsync(db, task, plan, step, run, target, validUntil, now, cancellationToken, retry);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // 3. Outcomes
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For every job of a run that ended: starts the next step when the step passed (or may fail), or ends the run on the endpoint
    /// and opens or resolves its alert. Returns the number handled.
    /// </summary>
    public async Task<int> FollowOutcomesAsync(CancellationToken cancellationToken)
    {
        List<Guid> ids;
        await using (var db = _dbFactory.CreateSystem())
        {
            ids = await (
                    from t in db.AutomationTaskRunTargets
                    join j in db.Jobs on t.JobId equals j.Id
                    where t.JobId != null && t.OutcomeHandledAt == null &&
                          j.State != JobState.PendingSignature && j.State != JobState.Queued && j.State != JobState.Running
                    orderby j.CompletedAt
                    select j.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
        }

        await IsolatedBatch.RunAsync(ids, batch => FollowBatchAsync(batch, cancellationToken), (jobId, ex) => EndUnstorableAsync(jobId, ex, cancellationToken));
        // What belongs to no job that ended: runs whose job is gone and alerts nothing resolves any more.
        return ids.Count + await FollowBatchAsync([], cancellationToken);
    }

    /// <summary>What a run says on an endpoint whose outcome cannot be stored.</summary>
    public const string NotStoredReason = "The result of this run could not be stored. See the output of its job.";

    /// <summary>Ends the run on an endpoint whose outcome the database refuses, so it does not come back every pass.</summary>
    private async Task EndUnstorableAsync(Guid jobId, Exception reason, CancellationToken cancellationToken)
    {
        Logger.LogError(reason, "The outcome of task job {JobId} cannot be stored; the run ends on its endpoint as failed, without an alert", jobId);
        await using var db = _dbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        await db.AutomationTaskStepRetries
            .Where(r => r.FinishedAt == null && r.JobId == jobId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.FinishedAt, now), cancellationToken);
        await db.AutomationTaskRunTargets.Where(t => t.JobId == jobId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.OutcomeHandledAt, now)
            .SetProperty(t => t.FinishedAt, now)
            .SetProperty(t => t.Outcome, TaskTargetOutcome.Failed)
            .SetProperty(t => t.Reason, NotStoredReason)
            .SetProperty(t => t.UpdatedAt, now), cancellationToken);
    }

    /// <summary>Handles the steps whose jobs these are, which ended; without any, what belongs to no ended step. Returns the number of runs without a job.</summary>
    private async Task<int> FollowBatchAsync(IReadOnlyList<Guid> jobIds, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = Time.GetUtcNow().UtcDateTime;
        // An anonymous projection, so the targets in it are tracked and the changes below are saved.
        var ended = (await (
                    from t in db.AutomationTaskRunTargets
                    join j in db.Jobs on t.JobId equals j.Id
                    where jobIds.Contains(j.Id) && t.OutcomeHandledAt == null &&
                          j.State != JobState.PendingSignature && j.State != JobState.Queued && j.State != JobState.Running
                    orderby j.CompletedAt
                    select new { Target = t, j.TaskStepId, j.State, j.Result, j.ExitCode, j.ExitStatus, j.TaskRetryId })
                .ToListAsync(cancellationToken))
            .Select(e => new EndedStep(e.Target, e.TaskStepId, e.State, e.Result, e.ExitCode, e.ExitStatus, e.TaskRetryId))
            .ToList();

        // A run whose job was deleted (retention, a deleted endpoint's jobs) can never move on: it ends.
        var orphans = await db.AutomationTaskRunTargets
            .Where(t => t.State == TaskTargetState.Started && t.JobId == null && t.FinishedAt == null)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var orphan in orphans)
        {
            Finish(orphan, TaskTargetOutcome.Failed, JobGoneReason, now);
        }

        // A step run again whose job was deleted, and the retries of the jobs that ended, are closed.
        var retryIds = ended.Where(e => e.RetryId is not null).Select(e => e.RetryId!.Value).ToList();
        var retries = await db.AutomationTaskStepRetries
            .Where(r => r.FinishedAt == null && r.HandledAt != null && (retryIds.Contains(r.Id) || r.JobId == null))
            .Take(BatchSize * 2)
            .ToListAsync(cancellationToken);
        foreach (var retry in retries)
        {
            retry.FinishedAt = now;
            if (retry.JobId is null)
            {
                retry.Reason = RetryJobGoneReason;
            }
        }

        var transitions = new List<AlertTransition>();
        var started = new List<Job>();
        if (ended.Count > 0)
        {
            var taskIds = ended.Select(e => e.Target.AutomationTaskId).Distinct().ToList();
            var tasks = await db.AutomationTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);
            var plans = await TaskPlan.LoadManyAsync(db, tasks.Values.ToList(), cancellationToken);
            var runIds = ended.Select(e => e.Target.RunId).Distinct().ToList();
            var runs = await db.AutomationTaskRuns.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
            var endpointIds = ended.Select(e => e.Target.EndpointId).Distinct().ToList();
            var endpoints = await db.Endpoints.AsNoTracking().Where(e => endpointIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.Hostname, cancellationToken);
            var inMaintenance = (await db.Endpoints.AsNoTracking()
                    .Where(e => endpointIds.Contains(e.Id))
                    .Where(MaintenanceRules.EndpointInMaintenance(now, db.MaintenanceWindowOccurrences, EffectivePolicies.Query(db)))
                    .Select(e => e.Id)
                    .ToListAsync(cancellationToken))
                .ToHashSet();
            var license = await _licenses.GetStatusAsync(db, cancellationToken);

            foreach (var outcome in ended)
            {
                var target = outcome.Target;
                target.OutcomeHandledAt = now;
                target.UpdatedAt = now;
                if (!tasks.TryGetValue(target.AutomationTaskId, out var task) || !runs.TryGetValue(target.RunId, out var run))
                {
                    Finish(target, TaskTargetOutcome.Cancelled, TaskOffReason, now);
                    continue;
                }

                var plan = plans[task.Id];
                if (plan.Find(outcome.StepId) is not { } step)
                {
                    Finish(target, TaskTargetOutcome.Failed, StepsChangedReason, now);
                    continue;
                }

                // A step run again (0.9.0) is that step only: the run is judged again, no next step follows.
                if (outcome.RetryId is null && AutomationTasks.MayContinue(step, outcome.State, outcome.Result, outcome.ExitCode, outcome.ExitStatus) &&
                    plan.After(step) is { } next)
                {
                    var reason = !task.Enabled ? SwitchedOffReason : await StartNextAsync(db, task, plan, next, run, target, license, started, now, cancellationToken);
                    if (reason is null)
                    {
                        continue;
                    }

                    // The next step could not start: the run ends here, as failed.
                    Finish(target, TaskTargetOutcome.Failed, Cut(reason, 500), now);
                    await AlertAsync(db, task, plan, target, run, endpoints, inMaintenance, transitions, now, cancellationToken, reason);
                    continue;
                }

                var result = await ResultOfRunAsync(db, plan, target, cancellationToken);
                // Failed only because steps never ran (a step run again passed, the ones after it did not run yet): say which.
                Finish(target, result.Outcome, result.Outcome == TaskTargetOutcome.Failed && result.Failed.Count == 0 ? NotRunReason(result.NotRun) : null, now);
                target.HasWarning = result.Warning.Job is not null;
                if (outcome.State is JobState.Cancelled)
                {
                    continue;
                }

                await AlertAsync(db, task, plan, target, run, endpoints, inMaintenance, transitions, now, cancellationToken, null);
            }
        }

        // An alert of a task that was deleted or no longer alerts has nothing left to resolve it: it resolves now.
        var alerting = await db.AutomationTasks.AsNoTracking().Where(t => t.AlertOnFailure).Select(t => t.Id.ToString()).ToListAsync(cancellationToken);
        var orphaned = await db.Alerts.Where(a => a.Kind == AlertKind.Task && a.State != AlertState.Resolved && !alerting.Contains(a.Target))
            .Take(BatchSize).ToListAsync(cancellationToken);
        foreach (var alert in orphaned)
        {
            Resolve(alert, ResolvedTaskGoneReason, transitions, now);
        }

        var licenseNow = await _licenses.GetStatusAsync(db, cancellationToken);
        var released = await AlertCleanup.ResolveNotManagedAsync(db, AlertKind.Task, licenseNow, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await _notifier.AddNotificationsAsync(db, transitions, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId).Concat(released), cancellationToken);
        foreach (var endpointId in started.Select(j => j.EndpointId).Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.Jobs, endpointId.ToString(), cancellationToken);
        }

        foreach (var taskId in ended.Select(e => e.Target.AutomationTaskId).Concat(orphans.Select(o => o.AutomationTaskId)).Distinct())
        {
            await _bus.PublishAsync(NotificationChannels.Tasks, taskId.ToString(), cancellationToken);
        }

        return orphans.Count;
    }

    private sealed record EndedStep(AutomationTaskRunTarget Target, Guid? StepId, JobState State, JobResult? Result, int? ExitCode,
        ExitStatus? ExitStatus, Guid? RetryId);

    /// <summary>"Step 5 has not run in this run." or "Steps 5, 6 and 7 have not run in this run."</summary>
    public static string NotRunReason(IReadOnlyList<int> positions) => positions.Count switch
    {
        0 => "A step has not run in this run.",
        1 => $"Step {positions[0]} has not run in this run. Run it on this endpoint to finish the run.",
        _ => $"Steps {string.Join(", ", positions.Take(positions.Count - 1))} and {positions[^1]} have not run in this run. Run them on this endpoint to finish the run."
    };

    /// <summary>
    /// Writes the job of the next step, or returns why it cannot start: the endpoint no longer applies or can no longer run every
    /// step. The endpoint is online (its last job just ended), so the job waits as long as a run by an event may.
    /// </summary>
    private static async Task<string?> StartNextAsync(FleetoDbContext db, AutomationTask task, TaskPlan plan, AutomationTaskStep next, AutomationTaskRun run,
        AutomationTaskRunTarget target, LicenseStatus license, List<Job> started, DateTime now, CancellationToken cancellationToken)
    {
        // Steps that changed place during the run can make a step that already ran the next one. It never runs twice in a run.
        if (await db.Jobs.AnyAsync(j => j.TaskRunId == target.RunId && j.EndpointId == target.EndpointId && j.TaskStepId == next.Id && j.TaskRetryId == null,
                cancellationToken))
        {
            return StepsChangedReason;
        }

        var label = AutomationTasks.StepLabel(next.Position, next.Kind, plan.ScriptOf(next)?.Name);
        var endpoints = await AutomationTaskTargets.LoadAsync(db, task, plan, license, [target.EndpointId], cancellationToken);
        if (endpoints.Count == 0)
        {
            return $"{Capitalize(label)} did not start: {NoLongerAppliesReason}";
        }

        if (endpoints[0].Problem is { } problem)
        {
            return $"{Capitalize(label)} did not start: {problem}";
        }

        var (job, reason) = await WriteStepJobAsync(db, task, plan, next, run, target, now + AutomationTasks.NextStepValidity(task), now, cancellationToken);
        if (job is null)
        {
            return $"{Capitalize(label)} did not start: {reason}";
        }

        started.Add(job);
        return null;
    }

    /// <summary>
    /// The jobs of a run on one endpoint, each judged by its step, the newest job of a step only (0.9.0: a user can run a step again): the
    /// run succeeded when every step of the task has a job and passed. <c>NotRun</c> holds the positions of the steps without a job.
    /// <c>Warning</c> is the last step that ended with an exit code its script lists as a warning (0.6.0).
    /// </summary>
    private static async Task<(TaskTargetOutcome Outcome, IReadOnlyList<(AutomationTaskStep Step, Job Job)> Failed, (AutomationTaskStep Step, Job Job) Warning,
        IReadOnlyList<int> NotRun)> ResultOfRunAsync(FleetoDbContext db, TaskPlan plan, AutomationTaskRunTarget target, CancellationToken cancellationToken)
    {
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.TaskRunId == target.RunId && j.EndpointId == target.EndpointId)
            .OrderBy(j => j.CreatedAt).ThenBy(j => j.TaskRetryId != null).ToListAsync(cancellationToken);
        var newest = new Dictionary<Guid, (AutomationTaskStep Step, Job Job)>();
        foreach (var job in jobs)
        {
            if (plan.Find(job.TaskStepId) is { } step)
            {
                newest[step.Id] = (step, job);
            }
        }

        var failed = new List<(AutomationTaskStep, Job)>();
        (AutomationTaskStep Step, Job Job) warning = default;
        foreach (var (step, job) in newest.Values.OrderBy(v => v.Step.Position))
        {
            if (!AutomationTasks.Passed(step, job.State, job.Result, job.ExitCode, job.ExitStatus))
            {
                failed.Add((step, job));
            }
            else if (job.ExitStatus == ExitStatus.Warning)
            {
                warning = (step, job);
            }
        }

        var notRun = plan.Steps.Where(s => !newest.ContainsKey(s.Id)).Select(s => s.Position).ToList();
        var outcome = newest.Values.Any(v => v.Job.State == JobState.Cancelled) ? TaskTargetOutcome.Cancelled
            : failed.Count == 0 && notRun.Count == 0 ? TaskTargetOutcome.Succeeded
            : TaskTargetOutcome.Failed;
        return (outcome, failed, warning, notRun);
    }

    /// <summary>
    /// Opens or resolves the alert of the task on the endpoint for a run that ended. A run that succeeded without a warning resolves
    /// it. A run that failed opens one when the task asks for it, outside maintenance: for a failed, lost or refused job, for an
    /// expired job of a later step (the endpoint was there for the step before), or when <paramref name="stopReason"/> says the next
    /// step did not start; an open alert of a warning goes up to the severity of the task. A run that succeeded with a warning
    /// (0.6.0) opens a warning when no alert is open. An expired first step is a missed run, not a failure.
    /// </summary>
    private static async Task AlertAsync(FleetoDbContext db, AutomationTask task, TaskPlan plan, AutomationTaskRunTarget target, AutomationTaskRun run,
        IReadOnlyDictionary<Guid, string> endpoints, HashSet<Guid> inMaintenance, List<AlertTransition> transitions, DateTime now,
        CancellationToken cancellationToken, string? stopReason)
    {
        var alertTarget = task.Id.ToString();
        var open = await db.Alerts.FirstOrDefaultAsync(a => a.EndpointId == target.EndpointId && a.Kind == AlertKind.Task &&
                                                            a.Target == alertTarget && a.State != AlertState.Resolved, cancellationToken)
                   ?? db.Alerts.Local.FirstOrDefault(a => a.EndpointId == target.EndpointId && a.Kind == AlertKind.Task &&
                                                          a.Target == alertTarget && a.State != AlertState.Resolved);
        var (outcome, failed, warning, _) = await ResultOfRunAsync(db, plan, target, cancellationToken);
        var hostname = endpoints.GetValueOrDefault(target.EndpointId, "the endpoint");
        if (stopReason is null && outcome == TaskTargetOutcome.Succeeded)
        {
            if (warning.Job is null)
            {
                if (open is not null)
                {
                    Resolve(open, ResolvedReason, transitions, now);
                }

                return;
            }

            if (!task.AlertOnFailure || open is not null || inMaintenance.Contains(target.EndpointId))
            {
                return;
            }

            var warningTitle = AutomationTasks.WarningTitle(task.Name, hostname, warning.Job.ExitCode, plan.Label(warning.Step));
            Open(db, task, target, run, AlertSeverity.Warning, warningTitle, null, transitions, now);
            return;
        }

        var alertable = failed.LastOrDefault(f => AutomationTasks.IsFailure(f.Job.State) || (f.Job.State == JobState.Expired && f.Step.Position > 1));
        if ((stopReason is null && alertable.Job is null) || !task.AlertOnFailure || inMaintenance.Contains(target.EndpointId))
        {
            return;
        }

        var title = alertable.Job is { } job && stopReason is null
            ? AutomationTasks.FailureTitle(task.Name, hostname, job.State, job.ExitCode, job.RefusalReason ?? job.Error, plan.Label(alertable.Step),
                alertable.Step.Kind == TaskStepKind.Restart)
            : Cut($"Task {task.Name} stopped on {hostname}: {stopReason} Open the run on the task to see its output.", 500);
        var detail = alertable.Job is { } failedJob ? failedJob.RefusalReason ?? failedJob.Error : stopReason;
        if (open is not null)
        {
            // An alert of a warning goes up when a later run fails; one that already says as much stays as it is.
            if (open.Severity < task.AlertSeverity)
            {
                open.Severity = task.AlertSeverity;
                open.Title = title;
                open.Detail = Cut($"Task {task.Name}, run {run.Id}. {detail}".Trim(), 2000);
                open.UpdatedAt = now;
                transitions.Add(new AlertTransition(open.Id, NotificationEvent.Escalated));
            }

            return;
        }

        Open(db, task, target, run, task.AlertSeverity, title, detail, transitions, now);
    }

    private static void Open(FleetoDbContext db, AutomationTask task, AutomationTaskRunTarget target, AutomationTaskRun run, AlertSeverity severity,
        string title, string? detail, List<AlertTransition> transitions, DateTime now)
    {
        var alert = new Alert
        {
            Id = Guid.NewGuid(), ClientId = target.ClientId, EndpointId = target.EndpointId, Kind = AlertKind.Task,
            Target = task.Id.ToString(), Severity = severity, State = AlertState.Open, Title = title,
            Detail = Cut($"Task {task.Name}, run {run.Id}. {detail}".Trim(), 2000),
            OpenedAt = now, UpdatedAt = now
        };
        db.Alerts.Add(alert);
        transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Opened));
    }

    private static void Finish(AutomationTaskRunTarget target, TaskTargetOutcome outcome, string? reason, DateTime now)
    {
        target.FinishedAt = now;
        target.Outcome = outcome;
        target.OutcomeHandledAt ??= now;
        target.UpdatedAt = now;
        if (reason is not null)
        {
            target.Reason = reason;
        }
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static void Resolve(Alert alert, string reason, List<AlertTransition> transitions, DateTime now)
    {
        alert.State = AlertState.Resolved;
        alert.ResolvedAt = now;
        alert.ResolvedReason = reason;
        alert.UpdatedAt = now;
        transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Resolved));
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    private static string Cut(string value, int max) => SafeText.Cut(value, max);
}
