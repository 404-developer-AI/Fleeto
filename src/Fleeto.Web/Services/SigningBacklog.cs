using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>
/// A limit on the jobs one user has waiting for a signature. fleeto-signer signs one after the other for the whole instance, configurations
/// and remote sessions included, so one user never fills its queue for everybody else.
/// </summary>
internal static class SigningBacklog
{
    public const int MaxWaitingPerUser = 1000;

    public const string Problem =
        "Too many jobs you started still wait to be signed. Wait a moment until they are on their way, then try again.";

    /// <summary>
    /// Null when the caller may add this many jobs, otherwise why not. Call it inside the transaction that writes them: runs of one user
    /// take turns until that transaction ends.
    /// </summary>
    public static async Task<string?> ProblemAsync(FleetoDbContext db, Caller caller, int added, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"fleeto-signing:" + caller.UserId.ToString("N")}, 0))",
            cancellationToken);
        var userId = caller.UserId;
        var waiting = await db.Jobs.IgnoreQueryFilters()
            .CountAsync(j => j.InitiatedByUserId == userId && j.State == JobState.PendingSignature, cancellationToken);
        return waiting + added > MaxWaitingPerUser ? Problem : null;
    }
}
