using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>
/// The rule for deleting what a group excludes. The permissions of the administration of the instance count only for a user whose groups give
/// every client, and a group for all clients gives that as soon as its last exclusion is gone. So deleting the last excluded client, site or
/// endpoint is refused when it would give a member such a permission the caller does not hold, as the group editor refuses the same change.
/// Two deletions that each leave the exclusion of the other would pass together, so the guard is held until the deletion is written
/// (dispose it after that): the next one waits and sees what is left.
/// </summary>
internal sealed class GroupExcludeGuard : IAsyncDisposable
{
    private const string TurnKey = "fleeto-group-exclusions";
    private readonly FleetoDbContext? _turn;

    private GroupExcludeGuard(string? problem, FleetoDbContext? turn)
    {
        Problem = problem;
        _turn = turn;
    }

    /// <summary>Why the deletion is refused, or null.</summary>
    public string? Problem { get; }

    // Closing the connection rolls back its transaction, which held nothing but the turn.
    public ValueTask DisposeAsync() => _turn?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>Takes the turn of a change of exclusions until the transaction of <paramref name="db"/> ends.</summary>
    public static Task TakeTurnAsync(FleetoDbContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({TurnKey}, 0))", cancellationToken);

    public static Task<GroupExcludeGuard> ClientAsync(IFleetoDbContextFactory dbFactory, Caller caller, Guid clientId, CancellationToken cancellationToken) =>
        CheckAsync(dbFactory, caller, db => db.UserGroupRules.Where(r => r.ClientId == clientId ||
            db.Sites.Any(s => s.Id == r.SiteId && s.ClientId == clientId) ||
            db.Endpoints.Any(e => e.Id == r.EndpointId && e.ClientId == clientId)), cancellationToken);

    public static Task<GroupExcludeGuard> SiteAsync(IFleetoDbContextFactory dbFactory, Caller caller, Guid siteId, CancellationToken cancellationToken) =>
        CheckAsync(dbFactory, caller, db => db.UserGroupRules.Where(r => r.SiteId == siteId), cancellationToken);

    public static Task<GroupExcludeGuard> EndpointsAsync(IFleetoDbContextFactory dbFactory, Caller caller, IReadOnlyCollection<Guid> endpointIds,
        CancellationToken cancellationToken)
    {
        var ids = endpointIds.ToArray();
        return CheckAsync(dbFactory, caller, db => db.UserGroupRules.Where(r => r.EndpointId != null && ids.Contains(r.EndpointId.Value)),
            cancellationToken);
    }

    private static async Task<GroupExcludeGuard> CheckAsync(IFleetoDbContextFactory dbFactory, Caller caller,
        Func<FleetoDbContext, IQueryable<UserGroupRule>> removed, CancellationToken cancellationToken)
    {
        if (caller.IsAdmin)
        {
            return new GroupExcludeGuard(null, null);
        }

        var db = dbFactory.CreateSystem();
        try
        {
            // Hardly any deletion touches an exclusion; only those wait for each other.
            if (!await removed(db).AnyAsync(r => r.Kind == UserGroupRuleKind.Exclude, cancellationToken))
            {
                await db.DisposeAsync();
                return new GroupExcludeGuard(null, null);
            }

            await db.Database.BeginTransactionAsync(cancellationToken);
            await TakeTurnAsync(db, cancellationToken);
            return new GroupExcludeGuard(await ProblemAsync(db, caller, removed, cancellationToken), db);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static async Task<string?> ProblemAsync(FleetoDbContext db, Caller caller, Func<FleetoDbContext, IQueryable<UserGroupRule>> removed,
        CancellationToken cancellationToken)
    {
        var gone = await removed(db).AsNoTracking().Where(r => r.Kind == UserGroupRuleKind.Exclude).Select(r => new { r.Id, r.GroupId })
            .ToListAsync(cancellationToken);
        if (gone.Count == 0)
        {
            return null;
        }

        var goneIds = gone.Select(r => r.Id).ToArray();
        var groupIds = gone.Select(r => r.GroupId).Distinct().ToArray();
        var opened = await db.UserGroups.AsNoTracking()
            .Where(g => groupIds.Contains(g.Id) && g.AllClients &&
                        !g.Rules.Any(r => r.Kind == UserGroupRuleKind.Exclude && !goneIds.Contains(r.Id)))
            .Select(g => new { g.Name, Members = g.Members.Select(m => m.UserId).ToList() })
            .ToListAsync(cancellationToken);
        foreach (var group in opened)
        {
            foreach (var userId in group.Members)
            {
                var (roles, granted) = await UserPermissions.LoadAsync(db, userId, cancellationToken);
                if (!roles.Contains(FleetoRoles.Admin) &&
                    granted.Any(p => Permissions.Find(p) is { InstanceWide: true } && !caller.Has(p)))
                {
                    return $"This is the last exclusion of group {group.Name}. Without it the group gives every client, and a member would get permissions of the administration of the instance that you do not have. Ask an admin to delete it.";
                }
            }
        }

        return null;
    }
}
