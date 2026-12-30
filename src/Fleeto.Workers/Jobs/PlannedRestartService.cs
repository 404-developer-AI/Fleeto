using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Jobs;

/// <summary>
/// Carries out the restarts users planned (0.9.0, Restart later), every 15 seconds:
/// <list type="bullet">
/// <item>at its time a planned restart gets its job, without a user; fleeto-signer checks the user who planned it again;</item>
/// <item>while an installation of updates by Fleeto runs on the endpoint the restart waits: it would break the package manager off;</item>
/// <item>a restart that did not start within <see cref="RestartRules.PlannedWindow"/> after its time, because the endpoint was offline, an
/// installation ran or the instance was down, is never made up for later: it fails with its reason and stays visible;</item>
/// <item>the end of the job closes it, or says why the endpoint did not restart;</item>
/// <item>closed ones are deleted after <see cref="Retention"/>.</item>
/// </list>
/// </summary>
public sealed class PlannedRestartService : WorkerLoop
{
    public const string TooLateReason = "Fleeto could not start the restart within 30 minutes after its time.";
    public const string InstallingReason = "An installation of updates was still running 30 minutes after the time of the restart.";
    public const string OfflineReason = "The endpoint was not online within 30 minutes after the time of the restart.";
    public const string UnknownReason = "The job of the restart is gone, or ended without an answer of the agent, so whether the endpoint restarted is unknown.";
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private const int BatchSize = 200;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;

    public PlannedRestartService(IFleetoDbContextFactory dbFactory, INotificationBus bus, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<PlannedRestartService> logger)
        : base("planned-restarts", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(15);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await ProcessAsync(cancellationToken);
        return false;
    }

    /// <summary>One pass. Returns the number of restarts whose state changed.</summary>
    public async Task<int> ProcessAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        List<Guid> open;
        await using (var db = _dbFactory.CreateSystem())
        {
            open = await db.EndpointRestarts.AsNoTracking()
                .Where(r => r.State == EndpointRestartState.Started || (r.State == EndpointRestartState.Planned && r.DueAt <= now))
                .OrderBy(r => r.DueAt).Select(r => r.Id).ToListAsync(cancellationToken);
            var cutoff = now - Retention;
            await db.EndpointRestarts.Where(r => r.ClosedAt != null && r.ClosedAt < cutoff).Take(BatchSize).ExecuteDeleteAsync(cancellationToken);
        }

        var changed = 0;
        foreach (var id in open)
        {
            try
            {
                if (await AdvanceAsync(id, now, cancellationToken) is not { } result)
                {
                    continue;
                }

                changed++;
                await _bus.PublishAsync(NotificationChannels.EndpointStatus, result.EndpointId.ToString(), cancellationToken);
                if (result.JobWritten)
                {
                    await _bus.PublishAsync(NotificationChannels.Jobs, result.EndpointId.ToString(), cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One restart that fails never holds up the others; the next pass tries again.
                Logger.LogError(ex, "Could not handle the planned restart {RestartId}", id);
            }
        }

        return changed;
    }

    /// <summary>Takes one restart a step further in one transaction, with its row locked: a user may cancel it at the same moment.</summary>
    private async Task<(Guid EndpointId, bool JobWritten)?> AdvanceAsync(Guid id, DateTime now, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var restart = (await db.EndpointRestarts.FromSql($"""SELECT * FROM "EndpointRestarts" WHERE "Id" = {id} FOR UPDATE""")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        var jobWritten = false;
        switch (restart?.State)
        {
            case EndpointRestartState.Planned when restart.DueAt <= now:
                var installing = await db.Jobs.AnyAsync(j => j.EndpointId == restart.EndpointId && j.Type == JobType.PatchInstall && j.State == JobState.Running,
                    cancellationToken);
                if (now >= restart.DueAt + RestartRules.PlannedWindow)
                {
                    Fail(db, restart, installing ? InstallingReason : TooLateReason, now);
                }
                else if (installing)
                {
                    return null;
                }
                else
                {
                    await WriteJobAsync(db, restart, now, cancellationToken);
                    jobWritten = true;
                }

                break;
            case EndpointRestartState.Started:
                var job = await db.Jobs.AsNoTracking().Where(j => j.Id == restart.JobId)
                    .Select(j => new { j.State, j.RefusalReason, j.Error }).SingleOrDefaultAsync(cancellationToken);
                switch (job?.State)
                {
                    case JobState.PendingSignature or JobState.Queued or JobState.Running:
                        return null;
                    case JobState.Succeeded:
                        restart.State = EndpointRestartState.Completed;
                        restart.ClosedAt = now;
                        break;
                    case JobState.Cancelled when string.IsNullOrEmpty(job.Error):
                        // Somebody cancelled its job on the Jobs tab, which is audited there. With an error it was the endpoint enrolling again.
                        restart.State = EndpointRestartState.Cancelled;
                        restart.ClosedAt = now;
                        break;
                    case JobState.Expired:
                        Fail(db, restart, OfflineReason, now);
                        break;
                    default:
                        Fail(db, restart, job?.RefusalReason ?? (string.IsNullOrEmpty(job?.Error) ? UnknownReason : job.Error), now);
                        break;
                }

                break;
            default:
                return null;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (restart.EndpointId, jobWritten);
    }

    private static async Task WriteJobAsync(FleetoDbContext db, EndpointRestart restart, DateTime now, CancellationToken cancellationToken)
    {
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = restart.ClientId, EndpointId = restart.EndpointId, BatchId = Guid.NewGuid(), Type = JobType.Restart,
            ScriptName = RestartRules.JobName, TimeoutSeconds = RestartRules.TimeoutSeconds(null), MaxOutputBytes = RestartRules.MaxOutputBytes,
            RunAs = JobRunAs.Service, CreatedAt = now, ValidUntil = restart.DueAt + RestartRules.PlannedWindow,
            InitiatedByUserId = AutomationTasks.AutomaticInitiator, InitiatedByName = restart.RequestedByName
        };

        // In this order: the database lets the workers write the job only while the restart is planned and due, and ask for its signature
        // only once the restart names it.
        db.Jobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        restart.JobId = job.Id;
        restart.State = EndpointRestartState.Started;
        await db.SaveChangesAsync(cancellationToken);
        db.SigningRequests.Add(new SigningRequest
        {
            Id = Guid.NewGuid(), ClientId = job.ClientId, Kind = SigningRequestKind.Job, SubjectId = job.Id, Payload = [],
            RequestedBy = "workers:planned-restarts", CreatedAt = now
        });
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.JobCreated, "Job", job.Id.ToString(), job.ClientId, AuditActorType.System,
            "fleeto-workers", "fleeto-workers",
            new { restart.EndpointId, Type = job.Type.ToString(), RestartId = restart.Id, RequestedBy = restart.RequestedByName, restart.DueAt, job.ValidUntil }), now));
    }

    private static void Fail(FleetoDbContext db, EndpointRestart restart, string reason, DateTime now)
    {
        restart.State = EndpointRestartState.Failed;
        restart.Reason = SafeText.Cut(reason, 1000);
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.EndpointRestartFailed, "Endpoint", restart.EndpointId.ToString(), restart.ClientId,
            AuditActorType.System, "fleeto-workers", "fleeto-workers", new { restart.DueAt, RequestedBy = restart.RequestedByName, restart.Reason }), now));
    }
}
