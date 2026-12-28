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
/// </summary>
internal static class GroupExcludeGuard
{
    public static Task<string?> ClientProblemAsync(IFleetoDbContextFactory dbFactory, Caller caller, Guid clientId, CancellationToken cancellationToken) =>
        ProblemAsync(dbFactory, caller, db => db.UserGroupRules.Where(r => r.ClientId == clientId ||
            db.Sites.Any(s => s.Id == r.SiteId && s.ClientId == clientId) ||
            db.Endpoints.Any(e => e.Id == r.EndpointId && e.ClientId == clientId)), cancellationToken);

    public static Task<string?> SiteProblemAsync(IFleetoDbContextFactory dbFactory, Caller caller, Guid siteId, CancellationToken cancellationToken) =>
        ProblemAsync(dbFactory, caller, db => db.UserGroupRules.Where(r => r.SiteId == siteId), cancellationToken);

    public static Task<string?> EndpointsProblemAsync(IFleetoDbContextFactory dbFactory, Caller caller, IReadOnlyCollection<Guid> endpointIds,
        CancellationToken cancellationToken)
    {
        var ids = endpointIds.ToArray();
        return ProblemAsync(dbFactory, caller, db => db.UserGroupRules.Where(r => r.EndpointId != null && ids.Contains(r.EndpointId.Value)),
            cancellationToken);
    }

    private static async Task<string?> ProblemAsync(IFleetoDbContextFactory dbFactory, Caller caller,
        Func<FleetoDbContext, IQueryable<UserGroupRule>> removed, CancellationToken cancellationToken)
    {
        if (caller.IsAdmin)
        {
            return null;
        }

        await using var db = dbFactory.CreateSystem();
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
