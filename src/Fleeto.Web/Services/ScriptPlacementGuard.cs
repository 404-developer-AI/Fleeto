using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>
/// The rule for scripts that start by themselves because an endpoint gets another place or class: the script checks and tasks that wait
/// there run on it from then on, so a caller that may not view and run scripts (<see cref="ScriptChecks.MayManage"/>) is refused when the
/// change adds one. Losing them is always allowed.
/// <para>
/// Use: <see cref="BeforeAsync"/> in the transaction of the change, then the change, saved, then <see cref="AddsScriptAsync"/> before the
/// commit; when it is true, return <see cref="Problem"/> without committing.
/// </para>
/// </summary>
public static class ScriptPlacementGuard
{
    public const string Problem =
        "This change would start script checks or tasks with a script on the endpoint, and only somebody who may view and run scripts can do that. Ask an admin, or choose another place or class.";

    // The tier is left out on purpose: an agent-only endpoint would run them once somebody switches it to managed.
    private static readonly string ChecksSql =
        "SELECT d.\"Id\" AS \"Value\" FROM \"CheckDefinitions\" d JOIN \"Endpoints\" e ON e.\"Id\" = @endpointId WHERE d.\"Type\" = 'Script' AND " +
        EffectiveCheckResolver.AppliesSql;

    /// <summary>What runs scripts on the endpoint now, or null for a caller that may start scripts (nothing to guard).</summary>
    public static async Task<HashSet<Guid>?> BeforeAsync(FleetoDbContext db, Caller caller, Guid endpointId, CancellationToken cancellationToken) =>
        ScriptChecks.MayManage(caller) ? null : await RunningAsync(db, endpointId, cancellationToken);

    /// <summary>True when a script check or task applies to the endpoint now that did not in <paramref name="before"/>.</summary>
    public static async Task<bool> AddsScriptAsync(FleetoDbContext db, HashSet<Guid>? before, Guid endpointId, CancellationToken cancellationToken) =>
        before is not null && !(await RunningAsync(db, endpointId, cancellationToken)).IsSubsetOf(before);

    private static async Task<HashSet<Guid>> RunningAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken)
    {
        // Whatever the groups of the caller show: what starts counts, not what the caller sees.
        var running = (await db.Database.SqlQueryRaw<Guid>(ChecksSql, new Npgsql.NpgsqlParameter("endpointId", endpointId))
            .ToListAsync(cancellationToken)).ToHashSet();
        var tasks = await ScriptChecks.WithScript(db, db.AutomationTasks.IgnoreQueryFilters().AsNoTracking().Where(t => t.Enabled))
            .ToListAsync(cancellationToken);
        foreach (var task in tasks)
        {
            if (await AutomationTaskTargets.Linked(db, task).IgnoreQueryFilters().AnyAsync(e => e.Id == endpointId, cancellationToken))
            {
                running.Add(task.Id);
            }
        }

        return running;
    }
}
