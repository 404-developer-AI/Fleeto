using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Services;

/// <summary>What <see cref="RestoreSettlement"/> ended.</summary>
public sealed record RestoreSettled(int Jobs, int TaskRuns, int StepsAgain, int Installations, int Restarts, int ProductChanges);

/// <summary>
/// Ends the work a restored database still has open (0.9.1, <c>fleeto-tool after-restore</c>), before the containers start. The backup is
/// hours or days old: its jobs may have run since, and its rounds and tasks would make up for the time in between, on every endpoint at
/// once. Nothing of before the restore starts any more; policies and tasks count from the restore. What Fleeto still had to remove or move in
/// Action1 waits for an admin, who may have decided otherwise since, and what Action1 holds is no longer known. Safe to run again.
/// </summary>
public static class RestoreSettlement
{
    public const string Reason = "The instance was restored from a backup before this started, so it did not start.";
    public const string UnderWayReason = "The instance was restored from a backup in which this was under way, so what follows did not start.";

    public static async Task<RestoreSettled> RunAsync(FleetoDbContext db, DateTime now, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.PatchRoundStates.ExecuteDeleteAsync(cancellationToken);
        await db.AutomationTaskStates.ExecuteDeleteAsync(cancellationToken);
        var jobs = await db.Jobs.Where(j => j.State == JobState.PendingSignature || j.State == JobState.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Cancelled).SetProperty(j => j.CompletedAt, now).SetProperty(j => j.Error, Reason),
                cancellationToken);
        var runs = await db.AutomationTaskRunTargets.Where(t => t.State == TaskTargetState.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, TaskTargetState.Skipped).SetProperty(t => t.Reason, Reason).SetProperty(t => t.UpdatedAt, now),
                cancellationToken);
        // A run that was under way in the backup: a job that runs still reports, and no step after it starts.
        runs += await db.AutomationTaskRunTargets.Where(t => t.State == TaskTargetState.Started && t.FinishedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Outcome, TaskTargetOutcome.Cancelled).SetProperty(t => t.FinishedAt, now)
                .SetProperty(t => t.OutcomeHandledAt, now).SetProperty(t => t.Reason, UnderWayReason).SetProperty(t => t.UpdatedAt, now), cancellationToken);
        var steps = await db.AutomationTaskStepRetries.Where(r => r.FinishedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.HandledAt, r => r.HandledAt ?? now).SetProperty(r => r.FinishedAt, now).SetProperty(r => r.Reason, Reason), cancellationToken);
        // Installations Fleeto did not hand out yet, and those of a round that waited for a second attempt after a restart of the endpoint. One
        // that a product or an endpoint already has is followed as before.
        var installations = await db.PatchDeploymentTargets
            .Where(t => t.State == PatchDeploymentTargetState.Pending && (t.JobId == null || t.InterruptedAt != null) &&
                        db.PatchDeployments.Any(d => d.Id == t.DeploymentId && (d.Engine == PatchEngine.Fleeto || d.State == PatchDeploymentState.Requested)))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, PatchDeploymentTargetState.Unknown).SetProperty(t => t.Message, Reason).SetProperty(t => t.UpdatedAt, now),
                cancellationToken);
        await db.PatchDeployments.Where(d => d.State == PatchDeploymentState.Requested)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, PatchDeploymentState.Failed).SetProperty(d => d.StatusMessage, Reason).SetProperty(d => d.CompletedAt, now),
                cancellationToken);
        var restarts = await db.EndpointRestarts.Where(r => r.State == EndpointRestartState.Planned && r.ClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, EndpointRestartState.Failed).SetProperty(r => r.Reason, Reason), cancellationToken);

        IntegrationOperationKind[] changes =
            [IntegrationOperationKind.DeleteTenant, IntegrationOperationKind.DeleteGroup, IntegrationOperationKind.MoveEndpoint, IntegrationOperationKind.RemoveEndpoint];
        var product = await db.IntegrationOperations.Where(o => changes.Contains(o.Kind) && o.NextAttemptAt < IntegrationOperation.Never)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextAttemptAt, IntegrationOperation.Never).SetProperty(o => o.LastError, Reason), cancellationToken);
        product += await db.PatchRequests.Where(r => r.CompletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedAt, now).SetProperty(r => r.Failure, Reason), cancellationToken);
        product += await db.Integrations.Where(i => i.RemovalRequestedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.RemovalRequestedAt, (DateTime?)null).SetProperty(i => i.RemovalRequestedByName, (string?)null)
                .SetProperty(i => i.Enabled, false).SetProperty(i => i.UpdatedAt, now), cancellationToken);
        // The automations may have been written since the backup: each is written once more.
        await db.IntegrationAutomations.Where(a => a.SyncedHash != string.Empty)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.SyncedHash, string.Empty), cancellationToken);

        var settled = new RestoreSettled(jobs, runs, steps, installations, restarts, product);
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.InstanceRestored, "Instance", string.Empty, null, AuditActorType.System, "fleeto-tool", "fleeto-tool",
            settled), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return settled;
    }
}
