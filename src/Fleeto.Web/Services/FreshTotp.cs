using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Identity;

namespace Fleeto.Web.Services;

/// <summary>
/// A fresh code of the Fleeto authenticator as proof that this user, now, takes an action that reaches many endpoints (0.9.0): the
/// same rule for every such action, approving a script included. A code is used once by an account, whatever for, its sign-in
/// included (<see cref="UsedTotpCodes"/>), so a code seen over a shoulder cannot be replayed within its window.
/// </summary>
internal static class FreshTotp
{
    /// <summary>Checks <paramref name="code"/> for the caller. Returns null when it is valid, otherwise the problem in words.</summary>
    /// <param name="action">What the code is for, as in "Choosing the patch management".</param>
    /// <param name="onWrongCode">Runs when the code was wrong, for example to write that to the audit log.</param>
    public static async Task<string?> VerifyAsync(IServiceScopeFactory scopeFactory, Caller caller, string? code, string action,
        DateTimeOffset now, Func<Task>? onWrongCode = null)
    {
        var normalized = new string((code ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        if (normalized.Length != 6)
        {
            return "Enter the 6-digit code from your authenticator app.";
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        // One code at a time per account, so a burst of guesses cannot outrun the lockout.
        using var turn = await scope.ServiceProvider.GetRequiredService<SignInGate>().EnterAsync(caller.UserId);
        if (turn is null)
        {
            return "Too many codes were entered at once. Wait a moment, then try again.";
        }

        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(caller.UserId.ToString());
        if (user is null || !user.TwoFactorEnabled)
        {
            return user?.IsLinkedToEntra == true
                ? $"{action} asks a code from the Fleeto authenticator app, also when you sign in with Microsoft. Set one up at /account/setup-2fa, then try again."
                : "Your account has no two-factor authentication. Set it up, then try again.";
        }

        if (await users.IsLockedOutAsync(user))
        {
            return "Your account is locked after too many wrong codes. Try again later.";
        }

        if (await UsedTotpCodes.ContainsAsync(users, user, normalized, now))
        {
            return "This code was already used. Wait for the next code in your authenticator app.";
        }

        if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, normalized))
        {
            await users.AccessFailedAsync(user);
            if (onWrongCode is not null)
            {
                await onWrongCode();
            }

            return "The code is not valid. Enter the current code from your authenticator app.";
        }

        await users.ResetAccessFailedCountAsync(user);
        await UsedTotpCodes.AddAsync(users, user, normalized, now);
        return null;
    }
}

/// <summary>
/// The authenticator codes an account used in the last minutes, as hashes in one authentication token of the user (0.9.1): the sign-in,
/// the set-up and every fresh code read and write the same list, so a code counts once for the account and not once per action. Callers
/// hold the turn of the account (<see cref="SignInGate"/>), so two of them never read the list at once.
/// </summary>
internal static class UsedTotpCodes
{
    internal const string TokenName = "UsedCodes";

    /// <summary>Longer than the provider accepts a code (its own time step and two either way).</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(3);

    public static async Task<bool> ContainsAsync(UserManager<ApplicationUser> users, ApplicationUser user, string code, DateTimeOffset now)
    {
        var hash = Hash(user, code);
        return (await ReadAsync(users, user, now)).Any(c => c.Hash == hash);
    }

    public static async Task AddAsync(UserManager<ApplicationUser> users, ApplicationUser user, string code, DateTimeOffset now)
    {
        var used = await ReadAsync(users, user, now);
        used.Add((Hash(user, code), now.UtcTicks));
        var saved = await users.SetAuthenticationTokenAsync(user, ScriptService.ApprovalTokenProvider, TokenName,
            string.Join(';', used.Select(c => c.Hash + "|" + c.Ticks.ToString(CultureInfo.InvariantCulture))));
        if (!saved.Succeeded)
        {
            throw new InvalidOperationException("The used authenticator code could not be recorded.");
        }
    }

    private static async Task<List<(string Hash, long Ticks)>> ReadAsync(UserManager<ApplicationUser> users, ApplicationUser user, DateTimeOffset now)
    {
        var used = new List<(string, long)>();
        foreach (var entry in (await users.GetAuthenticationTokenAsync(user, ScriptService.ApprovalTokenProvider, TokenName) ?? string.Empty)
                     .Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Split('|') is [var hash, var text] && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
                now.UtcTicks - ticks < Window.Ticks)
            {
                used.Add((hash, ticks));
            }
        }

        return used;
    }

    private static string Hash(ApplicationUser user, string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id.ToString("N") + ":" + code)));
}
