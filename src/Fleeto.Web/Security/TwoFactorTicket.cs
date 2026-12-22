using System.Security.Claims;
using Fleeto.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace Fleeto.Web.Security;

/// <summary>
/// The ticket a browser holds between the first factor (password or Entra ID) and the authenticator code. It carries the security
/// stamp of that moment, so a new password, a link to Entra ID, an unlink or a role change ends it like a completed session. Identity
/// makes its own ticket without a stamp; <see cref="IsCurrent"/> refuses that one.
/// </summary>
public static class TwoFactorTicket
{
    /// <summary>Issues the ticket, replacing one the response already carries.</summary>
    /// <param name="route">How the first factor came in, or null for a password.</param>
    public static Task IssueAsync(HttpContext context, ApplicationUser user, string? route = null)
    {
        var identity = new ClaimsIdentity(IdentityConstants.TwoFactorUserIdScheme);
        identity.AddClaim(new Claim(ClaimTypes.Name, user.Id.ToString()));
        identity.AddClaim(new Claim(TwoFactorGate.SecurityStampClaimType, user.SecurityStamp ?? string.Empty));
        if (route is not null)
        {
            identity.AddClaim(new Claim(ClaimTypes.AuthenticationMethod, route));
        }

        return context.SignInAsync(IdentityConstants.TwoFactorUserIdScheme, new ClaimsPrincipal(identity));
    }

    /// <summary>True while the first factor behind the ticket still stands. The user must be read from the database just before.</summary>
    public static bool IsCurrent(ClaimsPrincipal? ticket, ApplicationUser user) =>
        user.SecurityStamp is { Length: > 0 } stamp &&
        string.Equals(ticket?.FindFirstValue(TwoFactorGate.SecurityStampClaimType), stamp, StringComparison.Ordinal);
}
