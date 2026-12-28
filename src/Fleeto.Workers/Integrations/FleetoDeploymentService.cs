using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Follows the deployments the Fleeto agent carries out (0.9.0 step 3, <c>PATCHING.md</c> §7): every endpoint of such a deployment has an
/// installation job, and its state is the state of that job. When a job ended its output gives the steps of the history (one line per
/// update, in the form of <see cref="PatchRules.ParseInstallOutput"/>) and what became of the restart. The deployment completes when
/// every endpoint has an answer, and is abandoned with the rest unknown after <see cref="PatchDeployment.FollowUntil"/>.
/// <para>
/// A round of a patch policy (0.9.0 step 4) is followed the same way; an endpoint of a round waits for its turn without a job
/// (<see cref="PatchDeploymentTarget.DueAt"/>, written by <see cref="PatchRoundService"/>), and when one of its endpoints ends the
/// "Scheduled patching" checks of that endpoint get their result at once.
/// </para>
/// <para>Woken by <c>fleeto_jobs</c>; every minute it also catches up, so a lost notification only delays the history.</para>
/// </summary>
public sealed class FleetoDeploymentService : WorkerLoop
{
    /// <summary>A job that ended this long ago without its whole output is read with what arrived.</summary>
    internal static readonly TimeSpan OutputGrace = TimeSpan.FromMinutes(10);

    /// <summary>Deployments read and saved together; a pass goes through all of them.</summary>
    internal const int BatchSize = 200;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly AlertNotificationService _notifier;
    private IDisposable? _subscription;

    public FleetoDeploymentService(IFleetoDbContextFactory dbFactory, INotificationBus bus, AlertNotificationService notifier, WorkerHeartbeat heartbeat,
        TimeProvider time, ILogger<FleetoDeploymentService> logger)
        : base("patch-installs", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _notifier = notifier;
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.Jobs, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await FollowAsync(cancellationToken);
        return false;
    }

    /// <summary>What an endpoint says whose installation ended with a result that cannot be stored.</summary>
    public const string NotStoredMessage =
        "The result of this installation could not be stored. The next scan shows what was installed; the output of the job may say more.";

    /// <summary>
    /// One pass over every open deployment by Fleeto, so deployments that stay open for a day never hide the newer ones. Returns the number
    /// looked at.
    /// </summary>
    public async Task<int> FollowAsync(CancellationToken cancellationToken)
    {
        List<Guid> ids;
        await using (var db = _dbFactory.CreateSystem())
        {
            ids = await Open(db).OrderBy(d => d.RequestedAt).ThenBy(d => d.Id).Select(d => d.Id).ToListAsync(cancellationToken);
        }

        foreach (var chunk in ids.Chunk(BatchSize))
        {
            await IsolatedBatch.RunAsync(chunk, batch => FollowBatchAsync(batch, null, cancellationToken), (id, ex) => EndUnstorableAsync(id, ex, cancellationToken));
        }

        return ids.Count;
    }

    private static IQueryable<PatchDeployment> Open(FleetoDbContext db) => db.PatchDeployments
        .Where(d => d.Engine == PatchEngine.Fleeto && (d.State == PatchDeploymentState.Requested || d.State == PatchDeploymentState.Running));

    /// <summary>
    /// Follows the endpoints of a deployment one by one after the database refused one of its results, and ends the endpoint it belongs to
    /// as unknown: left open it would come back every pass and be left out of every later round.
    /// </summary>
    private async Task EndUnstorableAsync(Guid id, Exception reason, CancellationToken cancellationToken)
    {
        Logger.LogError(reason, "A result of deployment {DeploymentId} cannot be stored; its endpoints are followed one by one", id);
        List<Guid> targets;
        await using (var db = _dbFactory.CreateSystem())
        {
            targets = await db.PatchDeploymentTargets
                .Where(t => t.DeploymentId == id && (t.State == PatchDeploymentTargetState.Pending || t.State == PatchDeploymentTargetState.Running))
                .Select(t => t.Id).ToListAsync(cancellationToken);
        }

        await IsolatedBatch.RunAsync(targets, batch => FollowBatchAsync([id], batch, cancellationToken), async (targetId, ex) =>
        {
            Logger.LogError(ex, "The result of target {TargetId} of deployment {DeploymentId} cannot be stored; it ends as unknown", targetId, id);
            await using var db = _dbFactory.CreateSystem();
            var now = Time.GetUtcNow().UtcDateTime;
            await db.PatchDeploymentTargets.Where(t => t.Id == targetId).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, PatchDeploymentTargetState.Unknown)
                .SetProperty(t => t.Message, NotStoredMessage)
                .SetProperty(t => t.UpdatedAt, now), cancellationToken);
        });

        // Ends the deployment when that was its last open endpoint.
        await FollowBatchAsync([id], [], cancellationToken);
        await _bus.PublishAsync(NotificationChannels.PatchDeployments, id.ToString(), cancellationToken);
    }

    /// <summary>Follows these deployments, and of their open endpoints only <paramref name="only"/> when given.</summary>
    private async Task FollowBatchAsync(IReadOnlyList<Guid> ids, IReadOnlyList<Guid>? only, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var open = await Open(db).Include(d => d.Targets).Where(d => ids.Contains(d.Id)).OrderBy(d => d.RequestedAt).ToListAsync(cancellationToken);
        var now = Time.GetUtcNow().UtcDateTime;
        var jobIds = open.SelectMany(d => d.Targets).Where(t => t.JobId != null).Select(t => t.JobId!.Value).ToList();
        var jobs = await db.Jobs.AsNoTracking().Where(j => jobIds.Contains(j.Id)).ToDictionaryAsync(j => j.Id, cancellationToken);
        var changed = new List<Guid>();
        var scheduled = new HashSet<Guid>();
        foreach (var deployment in open)
        {
            var before = deployment.Targets.Select(t => (t.State, t.Restart, t.Message, t.RestartDueAt, t.RestartPostponeLeftMinutes, t.RestartPostponed)).ToList();
            foreach (var target in deployment.Targets.Where(t => t.State is PatchDeploymentTargetState.Pending or PatchDeploymentTargetState.Running &&
                                                                 (only is null || only.Contains(t.Id))))
            {
                var job = target.JobId is { } jobId ? jobs.GetValueOrDefault(jobId) : null;
                await FollowTargetAsync(db, deployment, target, job, now, cancellationToken);
            }

            var ended = deployment.Targets.All(t => t.State is not (PatchDeploymentTargetState.Pending or PatchDeploymentTargetState.Running));
            if (!ended && deployment.FollowUntil is { } until && now > until)
            {
                foreach (var target in deployment.Targets.Where(t => t.State is PatchDeploymentTargetState.Pending or PatchDeploymentTargetState.Running))
                {
                    target.State = PatchDeploymentTargetState.Unknown;
                    target.Message = "Fleeto stopped following this endpoint: its installation never reported an end. The next scan shows what was installed.";
                    target.UpdatedAt = now;
                }

                Complete(db, deployment, PatchDeploymentState.Abandoned, now);
            }
            else if (ended)
            {
                Complete(db, deployment, PatchDeploymentState.Completed, now);
            }

            if (!before.SequenceEqual(deployment.Targets.Select(t => (t.State, t.Restart, t.Message, t.RestartDueAt, t.RestartPostponeLeftMinutes,
                    t.RestartPostponed))) ||
                !deployment.IsOpen)
            {
                changed.Add(deployment.Id);
                if (deployment.RoundAt is not null)
                {
                    scheduled.UnionWith(deployment.Targets.Where(t => t.State is not (PatchDeploymentTargetState.Pending or PatchDeploymentTargetState.Running))
                        .Select(t => t.EndpointId));
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await EvaluateScheduledAsync(db, scheduled, now, cancellationToken);
        foreach (var id in changed)
        {
            await _bus.PublishAsync(NotificationChannels.PatchDeployments, id.ToString(), cancellationToken);
        }
    }

    /// <summary>The "Scheduled patching" checks of endpoints whose round ended, so a round that succeeded clears its alert at once.</summary>
    private async Task EvaluateScheduledAsync(FleetoDbContext db, IReadOnlyCollection<Guid> endpointIds, DateTime now, CancellationToken cancellationToken)
    {
        if (endpointIds.Count == 0)
        {
            return;
        }

        var (written, transitions) = await ScheduledPatchingChecks.EvaluateAsync(db, endpointIds, now, cancellationToken);
        if (written.Count == 0 && transitions.Count == 0)
        {
            return;
        }

        await _notifier.AddNotificationsAsync(db, transitions, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await AlertCleanup.PublishAsync(_bus, transitions.Select(t => t.AlertId), cancellationToken);
        foreach (var endpointId in written)
        {
            await _bus.PublishAsync(NotificationChannels.CheckResults, endpointId.ToString(), cancellationToken);
        }
    }

    /// <summary>
    /// The state of one endpoint from its installation job. A job that ended gets its steps and restart from its output, once that has
    /// arrived (or after <see cref="OutputGrace"/> with what arrived).
    /// <para>
    /// When the endpoint shut down during the first installation of a round, the target stays open with
    /// <see cref="PatchDeploymentTarget.InterruptedAt"/> for the second attempt that <see cref="PatchRoundService"/> decides on
    /// (<c>PATCHING.md</c> §20). Its job stays the first one until then, so the previous release ends it as unknown after a rollback.
    /// </para>
    /// </summary>
    private static async Task FollowTargetAsync(FleetoDbContext db, PatchDeployment deployment, PatchDeploymentTarget target, Job? job, DateTime now,
        CancellationToken cancellationToken)
    {
        if (job is null && target.JobId is null && target.DueAt is not null)
        {
            // A round's endpoint whose turn has not come: PatchRoundService writes its job then.
            return;
        }

        if (job is null)
        {
            target.State = PatchDeploymentTargetState.Unknown;
            target.Message = "The installation job of this endpoint no longer exists.";
            target.UpdatedAt = now;
            return;
        }

        var round = deployment is { RoundAt: not null, FeatureUpdate: false };
        var second = job.PatchAttempt > 1;
        var triedAgain = round && !second && job.Interruption == JobInterruption.EndpointRestarted;
        if (triedAgain && target.InterruptedAt is not null)
        {
            return;
        }

        var (state, message) = job.State switch
        {
            JobState.PendingSignature or JobState.Queued => (PatchDeploymentTargetState.Pending, second ? PatchRounds.SecondAttemptMessage : null),
            JobState.Running => (PatchDeploymentTargetState.Running, second ? PatchRounds.SecondAttemptMessage : null),
            JobState.Succeeded => (PatchDeploymentTargetState.Succeeded, second ? PatchRounds.SecondAttemptDoneMessage : null),
            JobState.Failed => (PatchDeploymentTargetState.Failed, job.Error ?? "An update could not be installed. The output of the job says why."),
            JobState.Refused => (PatchDeploymentTargetState.Unknown, job.RefusalReason ?? "The installation was refused."),
            JobState.Expired => (PatchDeploymentTargetState.Unknown, "The endpoint was not online before the installation expired. Nothing was installed."),
            JobState.Lost when triedAgain => (PatchDeploymentTargetState.Pending, PatchRounds.InterruptedWaitsMessage),
            JobState.Lost when job.Interruption == JobInterruption.EndpointRestarted => (PatchDeploymentTargetState.Unknown,
                second ? PatchRounds.InterruptedAgainMessage
                : deployment.FeatureUpdate ? PatchRounds.InterruptedFeatureUpdateMessage
                : PatchRounds.InterruptedByHandMessage),
            // Given up by the server only: a laptop that went down during its round reports why when it is back within the retry window.
            JobState.Lost when round && job.Result is null && now < job.ValidUntil => (PatchDeploymentTargetState.Running, PatchRounds.NoReportYetMessage),
            JobState.Lost => (PatchDeploymentTargetState.Unknown,
                "The agent stopped while it installed, so whether everything was installed is unknown. The next scan shows what was installed."),
            JobState.Cancelled => (PatchDeploymentTargetState.Unknown, "The installation was cancelled before it reached the endpoint."),
            _ => (PatchDeploymentTargetState.Unknown, null)
        };
        var ended = job.CompletedAt is not null && (triedAgain || state is not (PatchDeploymentTargetState.Pending or PatchDeploymentTargetState.Running));
        if (ended && job.Result is not null && job.OutputState != JobOutputState.Complete && now - job.CompletedAt!.Value < OutputGrace)
        {
            // The output is still on its way; the state waits for it so the history and the restart arrive together.
            state = PatchDeploymentTargetState.Running;
            triedAgain = false;
        }

        if (state != target.State || message != target.Message)
        {
            target.State = state;
            target.Message = message is null ? null : Cut(message, 1000);
            target.UpdatedAt = now;
        }

        if (state is PatchDeploymentTargetState.Running && job.State == JobState.Running && deployment.AutoReboot)
        {
            await FollowRestartAsync(db, target, job.Id, cancellationToken);
            return;
        }

        if ((state is PatchDeploymentTargetState.Pending or PatchDeploymentTargetState.Running && !triedAgain) || job.Result is null)
        {
            return;
        }

        if (job.Interruption == JobInterruption.EndpointRestarted)
        {
            target.InterruptedAt = job.CompletedAt;
        }

        var chunks = await db.JobOutputChunks.AsNoTracking()
            .Where(c => c.JobId == job.Id && c.Stream == JobStream.Stdout)
            .OrderBy(c => c.Sequence)
            .Select(c => c.Data)
            .ToListAsync(cancellationToken);
        var output = Encoding.UTF8.GetString([.. chunks.SelectMany(c => c)]);
        var report = PatchRules.ReadInstallOutput(output);
        target.Restart = report.Restart;
        target.RestartDueAt = null;
        target.RestartPostponeLeftMinutes = null;
        target.RestartPostponed = false;
        if (state == PatchDeploymentTargetState.Failed)
        {
            // How many updates failed says more than the error of the job; the UI shows "Partly installed" when some did install.
            target.Message = Cut(PatchRules.FailureMessage(report.Updates, job.Error), 1000);
        }

        var position = 0;
        if (second)
        {
            // The history keeps the first attempt; the second follows it.
            position = await db.PatchDeploymentSteps.Where(s => s.TargetId == target.Id).MaxAsync(s => (int?)s.Position, cancellationToken) + 1 ?? 0;
        }
        else
        {
            db.PatchDeploymentSteps.RemoveRange(await db.PatchDeploymentSteps.Where(s => s.TargetId == target.Id).ToListAsync(cancellationToken));
        }

        foreach (var line in report.Updates)
        {
            db.PatchDeploymentSteps.Add(new PatchDeploymentStep
            {
                Id = Guid.NewGuid(),
                TargetId = target.Id,
                ClientId = target.ClientId,
                Position = position++,
                Time = job.CompletedAt,
                Operation = "Install",
                Status = PatchRules.StatusWord(line.Status),
                Details = Cut(line.Title.Length > 0 ? line.Title : line.Id, 2000)
            });
        }

        // What became of the restart notice (PATCHING.md section 17), after the updates. Without a time of their own: the history shows them
        // first, newest on top, and a postpone names the time it restarts at.
        foreach (var e in report.RestartEvents)
        {
            var (status, details) = PatchRules.DescribeRestartEvent(e);
            db.PatchDeploymentSteps.Add(new PatchDeploymentStep
            {
                Id = Guid.NewGuid(),
                TargetId = target.Id,
                ClientId = target.ClientId,
                Position = position++,
                Time = null,
                Operation = "Restart",
                Status = status,
                Details = Cut(details, 2000)
            });
        }

        if (job.Interruption == JobInterruption.EndpointRestarted)
        {
            db.PatchDeploymentSteps.Add(new PatchDeploymentStep
            {
                Id = Guid.NewGuid(),
                TargetId = target.Id,
                ClientId = target.ClientId,
                Position = position,
                Time = job.CompletedAt,
                Operation = "Install",
                Status = "Interrupted",
                Details = PatchRounds.Interrupted
            });
        }

        target.StepsReadAt = now;
    }

    /// <summary>
    /// The restart of an installation that waits for it (PATCHING.md section 17): the notice counts down or the user postponed it. Only the
    /// end of the output is read, where the agent writes its restart lines, so a pass never reads the whole output of a running job.
    /// </summary>
    private static async Task FollowRestartAsync(FleetoDbContext db, PatchDeploymentTarget target, Guid jobId, CancellationToken cancellationToken)
    {
        var tails = await db.Database.SqlQueryRaw<RestartTail>(RestartTailSql, jobId).ToListAsync(cancellationToken);
        if (tails.Count == 0)
        {
            return;
        }

        var text = Encoding.UTF8.GetString([.. tails.OrderBy(t => t.Sequence).SelectMany(t => t.Data)]);
        var report = PatchRules.ReadInstallOutput(text);
        if (report.Restart is not { } restart)
        {
            return;
        }

        target.Restart = restart;
        target.RestartDueAt = report.RestartDueAt;
        target.RestartPostponeLeftMinutes = report.RestartDueAt is null ? null : report.RestartLeftMinutes;
        target.RestartPostponed = report.RestartDueAt is not null && report.Postponed;
    }

    /// <summary>The last 4 KiB of the two newest stdout chunks of a job.</summary>
    private const string RestartTailSql = """
        SELECT "Sequence", substring("Data" FROM greatest(octet_length("Data") - 4095, 1)) AS "Data"
        FROM "JobOutputChunks"
        WHERE "JobId" = {0} AND "Stream" = 'Stdout'
        ORDER BY "Sequence" DESC
        LIMIT 2
        """;

    /// <summary>The end of one output chunk.</summary>
    private sealed class RestartTail
    {
        public long Sequence { get; set; }
        public byte[] Data { get; set; } = [];
    }

    /// <summary>Ends the deployment and audits it with its counts, never a package list.</summary>
    private static void Complete(FleetoDbContext db, PatchDeployment deployment, PatchDeploymentState state, DateTime now)
    {
        deployment.State = state;
        deployment.CompletedAt = now;
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.PatchDeploymentCompleted, "PatchDeployment", deployment.Id.ToString(),
            deployment.ClientId, AuditActorType.System, "fleeto-workers", "fleeto-workers", new
            {
                Engine = deployment.Engine.ToString(),
                State = state.ToString(),
                Succeeded = deployment.Targets.Count(t => t.State == PatchDeploymentTargetState.Succeeded),
                Failed = deployment.Targets.Count(t => t.State == PatchDeploymentTargetState.Failed),
                Unknown = deployment.Targets.Count(t => t.State == PatchDeploymentTargetState.Unknown),
                Restarted = deployment.Targets.Count(t => t.Restart == PatchTargetRestart.Restarted)
            }), now));
    }

    private static string Cut(string value, int max) => SafeText.Cut(value, max);
}
