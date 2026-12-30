using System.Security.Claims;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Security;

/// <summary>
/// One sign-in session of web (0.9.1): everything that carries the same cookie, so all tabs of one browser. The cookie holds a random id of
/// the session; signing out writes that id to the database, and from then on every page, circuit and copy of the cookie with it is refused.
/// Other browsers of the user stay signed in: what ends all sessions of a user is a new security stamp.
/// <para>
/// It also binds something that outlives a service call, such as a remote session connection, to the session that asks for it.
/// <see cref="CurrentUser"/> keeps its caller for a few seconds, and a change that ends sessions revokes the connections
/// that exist at that moment. So the transaction that writes a new connection reads the security stamp and the session again and holds the row
/// of the user: the change either waits and then finds the connection, or is committed and the connection is refused.
/// </para>
/// </summary>
public static class SignInSession
{
    public const string EndedProblem = "Your sign-in session ended because your account was changed. Sign in again.";

    /// <summary>Claim on the cookie with the random id of the session.</summary>
    public const string ClaimType = "fleeto:session";

    /// <summary>How long a signed-out id is kept: longer than the 12 hours any copy of its cookie can still be valid.</summary>
    public static readonly TimeSpan KeepEnded = TimeSpan.FromDays(2);

    /// <summary>The id of the session, or null for a cookie without one.</summary>
    public static Guid? IdOf(ClaimsPrincipal? user) => Guid.TryParse(user?.FindFirstValue(ClaimType), out var id) ? id : null;

    /// <summary>Gives every new cookie a session id and refuses a cookie whose session was signed out, or that has no id (from before 0.9.1).</summary>
    public static void Configure(CookieAuthenticationOptions options)
    {
        options.Events.OnSigningIn = context =>
        {
            if (context.Principal?.Identities.FirstOrDefault() is { } identity && IdOf(context.Principal) is null)
            {
                // A cookie that is issued again for the same user (a changed second factor) stays the same session.
                var current = context.HttpContext.User;
                var same = current.FindFirstValue(ClaimTypes.NameIdentifier) is { } user && user == identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                identity.AddClaim(new Claim(ClaimType, ((same ? IdOf(current) : null) ?? Guid.NewGuid()).ToString("D")));
            }

            return Task.CompletedTask;
        };

        var validate = options.Events.OnValidatePrincipal;
        options.Events.OnValidatePrincipal = async context =>
        {
            // First: the validation of the security stamp can renew the cookie.
            if (IdOf(context.Principal) is null ||
                await HasEndedAsync(context.HttpContext.RequestServices.GetRequiredService<IFleetoDbContextFactory>(), context.Principal!, context.HttpContext.RequestAborted))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                return;
            }

            await validate(context);
        };
    }

    /// <summary>Keeps the id on a principal Identity builds again from the user store, which does not know the session.</summary>
    public static void CarryOver(ClaimsPrincipal? current, ClaimsPrincipal? refreshed)
    {
        if (IdOf(current) is { } id && IdOf(refreshed) is null)
        {
            refreshed?.Identities.FirstOrDefault()?.AddClaim(new Claim(ClaimType, id.ToString("D")));
        }
    }

    public static async Task<bool> HasEndedAsync(IFleetoDbContextFactory dbFactory, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (IdOf(user) is not { } id)
        {
            return false;
        }

        await using var db = dbFactory.CreateSystem();
        return await db.EndedSignInSessions.AsNoTracking().AnyAsync(s => s.SessionId == id, cancellationToken);
    }

    /// <summary>
    /// Ends the session: its cookie, its open pages, its links for Fleeto Connect and its remote session connections. The caller publishes
    /// the change afterwards, so pages reload and the gateway ends the connections at once.
    /// </summary>
    public static async Task EndAsync(IFleetoDbContextFactory dbFactory, Guid userId, Guid sessionId, DateTime now, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.CreateSystem();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Waits for a connection that is being written, or makes it wait and find the session ended (HoldAsync).
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "AspNetUsers" WHERE "Id" = {userId} FOR NO KEY UPDATE""", cancellationToken);
        await db.EndedSignInSessions.Where(s => s.EndedAt < now - KeepEnded).ExecuteDeleteAsync(cancellationToken);
        if (!await db.EndedSignInSessions.AnyAsync(s => s.SessionId == sessionId, cancellationToken))
        {
            db.EndedSignInSessions.Add(new EndedSignInSession { SessionId = sessionId, UserId = userId, EndedAt = now });
            await db.SaveChangesAsync(cancellationToken);
        }

        await db.RemoteSessionClaims
            .Where(c => c.SignInSessionId == sessionId && c.UserId == userId && c.ExpiresAt > now && !db.RemoteSessionParticipants.Any(p => p.Id == c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, now), cancellationToken);
        await db.RemoteSessionParticipants
            .Where(p => p.SignInSessionId == sessionId && p.UserId == userId && p.EndedAt == null && p.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.RevokedAt, now), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Call first in the transaction. False when the session of the caller ended; a caller without a session (an API key) passes.</summary>
    public static async Task<bool> HoldAsync(FleetoDbContext db, Caller caller, CancellationToken cancellationToken)
    {
        if (caller.SecurityStamp is null && caller.SignInSessionId is null)
        {
            return true;
        }

        var stored = await db.Database
            .SqlQuery<string?>($"""SELECT "SecurityStamp" AS "Value" FROM "AspNetUsers" WHERE "Id" = {caller.UserId} FOR SHARE""")
            .ToListAsync(cancellationToken);
        if (stored.Count != 1 || (caller.SecurityStamp is { } stamp && !string.Equals(stored[0], stamp, StringComparison.Ordinal)))
        {
            return false;
        }

        return caller.SignInSessionId is not { } sessionId || !await db.EndedSignInSessions.AnyAsync(s => s.SessionId == sessionId, cancellationToken);
    }
}
