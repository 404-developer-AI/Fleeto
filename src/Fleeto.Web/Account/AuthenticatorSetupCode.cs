using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Identity;

namespace Fleeto.Web.Account;

/// <summary>
/// The one-time code a linked user needs to set up its first Fleeto authenticator while Fleeto asks its own code (after 0.9.1). Web cannot
/// check a token of Microsoft itself: the workers tell it who signed in. Without this code their word alone would be enough to give a user
/// an authenticator. A user manager creates the code in Settings, Users and gives it to the person; a local user proves itself with its password.
/// <para>
/// Only a hash is stored, over the user and its Entra ID account too, so linking the user to another account makes the code worthless.
/// </para>
/// </summary>
public static class AuthenticatorSetupCode
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    internal const string TokenName = "AuthenticatorSetupCode";

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>20 characters of 5 bits: 100 bits, so a plain hash is enough.</summary>
    private const int Length = 20;

    /// <summary>Without readable settings the answer is yes.</summary>
    public static bool IsNeeded(ApplicationUser user, EntraSignInSettings? settings) =>
        user.IsLinkedToEntra && settings?.MicrosoftHandlesSecondFactor != true;

    /// <summary>Makes a new code, which replaces an earlier one, and returns it as it is shown once.</summary>
    internal static async Task<string?> CreateAsync(UserManager<ApplicationUser> users, ApplicationUser user, DateTimeOffset now)
    {
        var code = RandomNumberGenerator.GetString(Alphabet, Length);
        var stored = Hash(user, code) + "|" + (now + Lifetime).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var result = await users.SetAuthenticationTokenAsync(user, AccountService.MarkerProvider, TokenName, stored);
        return result.Succeeded ? string.Join('-', code.Chunk(5).Select(c => new string(c))) : null;
    }

    internal static async Task<bool> IsValidAsync(UserManager<ApplicationUser> users, ApplicationUser user, string? code, DateTimeOffset now)
    {
        var stored = (await users.GetAuthenticationTokenAsync(user, AccountService.MarkerProvider, TokenName))?.Split('|');
        if (string.IsNullOrWhiteSpace(code) || code.Length > 100 || stored is not [var hash, var until] ||
            !DateTimeOffset.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires) ||
            now >= expires || StoredTimes.IsInFuture(expires - Lifetime, now))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(Hash(user, code)));
    }

    internal static Task RemoveAsync(UserManager<ApplicationUser> users, ApplicationUser user) =>
        users.RemoveAuthenticationTokenAsync(user, AccountService.MarkerProvider, TokenName);

    private static string Hash(ApplicationUser user, string code)
    {
        var normalized = new string(code.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{user.Id:D}|{user.EntraObjectId:D}|{normalized}")));
    }
}
