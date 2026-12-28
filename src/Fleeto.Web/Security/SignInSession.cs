using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Security;

/// <summary>
/// Binds something that outlives a service call, such as a remote session connection, to the sign-in session that asks for it (0.9.1).
/// <see cref="CurrentUser"/> keeps its caller for a few seconds, and a change that ends the sessions of a user revokes the connections
/// that exist at that moment. So the transaction that writes a new connection reads the security stamp again and holds the row of the
/// user: the change either waits and then finds the connection, or is committed and the connection is refused.
/// </summary>
public static class SignInSession
{
    public const string EndedProblem = "Your sign-in session ended because your account was changed. Sign in again.";

    /// <summary>Call first in the transaction. False when the session of the caller ended; a caller without a session (an API key, a claim) passes.</summary>
    public static async Task<bool> HoldAsync(FleetoDbContext db, Caller caller, CancellationToken cancellationToken)
    {
        if (caller.SecurityStamp is not { } stamp)
        {
            return true;
        }

        var stored = await db.Database
            .SqlQuery<string?>($"""SELECT "SecurityStamp" AS "Value" FROM "AspNetUsers" WHERE "Id" = {caller.UserId} FOR SHARE""")
            .ToListAsync(cancellationToken);
        return stored.Count == 1 && string.Equals(stored[0], stamp, StringComparison.Ordinal);
    }
}
