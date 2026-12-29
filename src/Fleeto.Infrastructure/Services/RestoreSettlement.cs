using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Services;

/// <summary>What <see cref="RestoreSettlement"/> ended.</summary>
public sealed record RestoreSettled(int Jobs, int TaskRuns, int StepsAgain, int Installations, int Restarts);

/// <summary>
/// Ends the work a restored database still has open (0.9.1, <c>fleeto-tool after-restore</c>), before the containers start. The backup is
/// hours or days old: its jobs may have run since, and its rounds and tasks would make up for the time in between, on every endpoint at
/// once. Nothing of before the restore starts any more; policies and tasks count from the restore. Safe to run again.
/// </summary>
public static class RestoreSettlement
{
    public const string Reason = "The instance was restored from a backup before this started, so it did not start.";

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
        var steps = await db.AutomationTaskStepRetries.Where(r => r.HandledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.HandledAt, now).SetProperty(r => r.FinishedAt, now).SetProperty(r => r.Reason, Reason), cancellationToken);
        // Installations Fleeto did not hand out yet. One that a product or an endpoint already has is followed as before.
        var installations = await db.PatchDeploymentTargets
            .Where(t => t.State == PatchDeploymentTargetState.Pending && t.JobId == null &&
                        db.PatchDeployments.Any(d => d.Id == t.DeploymentId && (d.Engine == PatchEngine.Fleeto || d.State == PatchDeploymentState.Requested)))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, PatchDeploymentTargetState.Unknown).SetProperty(t => t.Message, Reason).SetProperty(t => t.UpdatedAt, now),
                cancellationToken);
        await db.PatchDeployments.Where(d => d.State == PatchDeploymentState.Requested)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, PatchDeploymentState.Failed).SetProperty(d => d.StatusMessage, Reason).SetProperty(d => d.CompletedAt, now),
                cancellationToken);
        var restarts = await db.EndpointRestarts.Where(r => r.State == EndpointRestartState.Planned && r.ClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, EndpointRestartState.Failed).SetProperty(r => r.Reason, Reason), cancellationToken);

        var settled = new RestoreSettled(jobs, runs, steps, installations, restarts);
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.InstanceRestored, "Instance", string.Empty, null, AuditActorType.System, "fleeto-tool", "fleeto-tool",
            settled), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return settled;
    }
}
