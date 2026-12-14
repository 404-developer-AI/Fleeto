using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Services;

/// <summary>What <see cref="FeatureUpdateRules"/> needs from the database, read the same way by the workers, fleeto-signer and web.</summary>
public static class FeatureUpdateQueries
{
    /// <summary>The release date per version of Windows.</summary>
    public static async Task<IReadOnlyDictionary<string, DateOnly>> ReleaseDatesAsync(FleetoDbContext db, CancellationToken cancellationToken) =>
        FeatureUpdateRules.ReleaseDates((await db.EndOfLifeReleases.AsNoTracking()
            .Where(r => r.Product == EndOfLifeProduct.Windows && r.ReleasedOn != null)
            .ToListAsync(cancellationToken)).Select(r => r.ToRelease()));

    /// <summary>
    /// The endpoints among these whose rounds tried a feature update <see cref="FeatureUpdateRules.MaxAttempts"/> times within the window.
    /// One that succeeded counts too: while the update is still offered, the upgrade did not last.
    /// </summary>
    public static async Task<HashSet<Guid>> ExhaustedAsync(FleetoDbContext db, IReadOnlyCollection<Guid> endpointIds, DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        if (endpointIds.Count == 0)
        {
            return [];
        }

        var since = nowUtc - FeatureUpdateRules.AttemptWindow;
        return [.. await (from t in db.PatchDeploymentTargets
                          join d in db.PatchDeployments on t.DeploymentId equals d.Id
                          where endpointIds.Contains(t.EndpointId) && d.FeatureUpdate && d.RequestedAt >= since && t.JobId != null &&
                                (t.State == PatchDeploymentTargetState.Succeeded || t.State == PatchDeploymentTargetState.Failed ||
                                 t.InterruptedAt != null)
                          group t by t.EndpointId into g
                          where g.Count() >= FeatureUpdateRules.MaxAttempts
                          select g.Key)
            .ToListAsync(cancellationToken)];
    }
}
