using System.Security.Cryptography;
using System.Text;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace Fleeto.Web.Security;

/// <summary>
/// Identity user store with the two-factor secrets protected at rest (CLAUDE.md, Secrets):
/// <list type="bullet">
/// <item>The authenticator (TOTP) key is sealed with the key of web (<see cref="SecondFactorSecrets"/>), bound to the user id, so a copied
/// row cannot be moved to another account.</item>
/// <item>Recovery codes are stored as hashes, sealed the same way: a code is short enough to be found from its hash alone. A code is shown
/// once and can be redeemed once.</item>
/// </list>
/// </summary>
public sealed class FleetoUserStore : UserStore<ApplicationUser, ApplicationRole, FleetoDbContext, Guid>
{
    /// <summary>Token provider name Identity uses for its own tokens (authenticator key, recovery codes).</summary>
    internal const string InternalLoginProvider = "[AspNetUserStore]";
    private const string AuthenticatorKeyTokenName = SecondFactorSecrets.AuthenticatorKeyName;
    private const string RecoveryCodeTokenName = SecondFactorSecrets.RecoveryCodesName;

    private readonly SecondFactorSecrets _secrets;

    public FleetoUserStore(FleetoDbContext context, SecondFactorSecrets secrets, IdentityErrorDescriber? describer = null)
        : base(context, describer)
    {
        _secrets = secrets;
    }

    public override Task SetAuthenticatorKeyAsync(ApplicationUser user, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var protectedKey = _secrets.Protect(AuthenticatorKeyTokenName, user.Id, key);
        return SetTokenAsync(user, InternalLoginProvider, AuthenticatorKeyTokenName, protectedKey, cancellationToken);
    }

    public override async Task<string?> GetAuthenticatorKeyAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var stored = await GetTokenAsync(user, InternalLoginProvider, AuthenticatorKeyTokenName, cancellationToken);
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        return _secrets.Open(AuthenticatorKeyTokenName, user.Id, stored);
    }

    public override Task ReplaceCodesAsync(ApplicationUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(recoveryCodes);
        var hashes = string.Join(";", recoveryCodes.Select(HashRecoveryCode));
        return SetTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName, _secrets.Protect(RecoveryCodeTokenName, user.Id, hashes), cancellationToken);
    }

    public override async Task<bool> RedeemCodeAsync(ApplicationUser user, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var stored = await StoredHashesAsync(user, cancellationToken);
        var hashes = stored.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        var candidate = Encoding.ASCII.GetBytes(HashRecoveryCode(code));

        // Compare against every stored hash in constant time, so timing does not reveal a partial match.
        var index = -1;
        for (var i = 0; i < hashes.Count; i++)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hashes[i]), candidate) && index < 0)
            {
                index = i;
            }
        }

        if (index < 0)
        {
            return false;
        }

        hashes.RemoveAt(index);
        await SetTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName,
            _secrets.Protect(RecoveryCodeTokenName, user.Id, string.Join(";", hashes)), cancellationToken);
        return true;
    }

    public override async Task<int> CountCodesAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var stored = await StoredHashesAsync(user, cancellationToken);
        return stored.Split(';', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private async Task<string> StoredHashesAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var stored = await GetTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName, cancellationToken);
        return string.IsNullOrEmpty(stored) ? string.Empty : _secrets.Open(RecoveryCodeTokenName, user.Id, stored);
    }

    /// <summary>
    /// SHA-256 of the normalized code; what is stored is sealed besides. Users may type a code with or without the hyphen, in any case.
    /// </summary>
    internal static string HashRecoveryCode(string code)
    {
        var normalized = code.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim().ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
