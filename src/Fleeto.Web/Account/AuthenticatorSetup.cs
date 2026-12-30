using System.Security.Claims;
using System.Security.Cryptography;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.DataProtection;

namespace Fleeto.Web.Account;

/// <summary>
/// Whether a session may set up a Fleeto authenticator (0.9.1). A session that came in with a second factor from Microsoft already has
/// full access, and script approval and patch management ask a code of the authenticator on top of it. If that session could set one up
/// by itself, the code would prove nothing more than the session. So it first signs in with Microsoft again, which leaves a sealed
/// cookie for this user, this security stamp and a few minutes. A session without full access can do nothing but set one up and needs none.
/// </summary>
public static class AuthenticatorSetup
{
    public const string CookieName = "__Host-fleeto-authenticator-setup";

    private const string ProtectorPurpose = "Fleeto.Web.Account.AuthenticatorSetup.v1";

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public static bool NeedsNewSignIn(HttpContext context, IDataProtectionProvider protection, ClaimsPrincipal session, ApplicationUser user) =>
        TwoFactorGate.HasMicrosoftSecondFactor(session) && user.IsLinkedToEntra && !IsAllowed(context, protection, user);

    internal static void Allow(HttpContext context, IDataProtectionProvider protection, ApplicationUser user) =>
        context.Response.Cookies.Append(CookieName, Protector(protection).Protect(Contents(user), Lifetime), new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            // Lax: the page is opened by the redirect that comes back from Microsoft.
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = Lifetime
        });

    internal static void Done(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/", Secure = true, SameSite = SameSiteMode.Lax });

    private static bool IsAllowed(HttpContext context, IDataProtectionProvider protection, ApplicationUser user)
    {
        if (context.Request.Cookies[CookieName] is not { Length: > 0 and < 4000 } sealedValue)
        {
            return false;
        }

        try
        {
            return string.Equals(Protector(protection).Unprotect(sealedValue), Contents(user), StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static string Contents(ApplicationUser user) => user.Id.ToString("D") + "\n" + user.SecurityStamp;

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider protection) =>
        protection.CreateProtector(ProtectorPurpose).ToTimeLimitedDataProtector();
}
