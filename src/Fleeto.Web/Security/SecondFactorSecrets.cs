using System.Globalization;
using Fleeto.Core.Domain;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Security;

/// <summary>
/// Seals the authenticator key and the recovery codes of a user with the <see cref="WebKey"/> (0.9.1), and still reads the values of
/// earlier releases. Those releases cannot read a sealed value, so for <see cref="RollbackPeriod"/> after the first start with the key
/// everything is written as before: an update that is rolled back leaves nobody without a second factor. After that every value is sealed.
/// </summary>
public sealed class SecondFactorSecrets(WebKey key, ISecretProtector protector)
{
    public const string AuthenticatorKeyName = "AuthenticatorKey";
    public const string RecoveryCodesName = "RecoveryCodes";

    public static readonly TimeSpan RollbackPeriod = TimeSpan.FromHours(24);

    private volatile bool _sealing;

    /// <summary>True once new values are sealed with the web key.</summary>
    public bool IsSealing => _sealing;

    public void StartSealing() => _sealing = true;

    public string Protect(string name, Guid userId, string value) => _sealing
        ? key.Seal(value, Context(name, userId))
        : name == AuthenticatorKeyName ? protector.Protect(SecretPurposes.Identity, value, Context(name, userId)) : value;

    public string Open(string name, Guid userId, string stored) => WebKey.IsSealed(stored)
        ? key.Open(stored, Context(name, userId))
        : name == AuthenticatorKeyName ? protector.Unprotect(SecretPurposes.Identity, stored, Context(name, userId)) : stored;

    private static string Context(string name, Guid userId) => name + "|" + userId.ToString("D");
}

/// <summary>Seals the stored values once a rollback of the update is no longer expected (<see cref="SecondFactorSecrets"/>).</summary>
public sealed class SecondFactorSealing(IFleetoDbContextFactory dbFactory, SettingsStore settings, SecondFactorSecrets secrets, TimeProvider time,
    ILogger<SecondFactorSealing> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval, time);
        do
        {
            try
            {
                if (await SealAsync(stoppingToken))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not seal the second-factor secrets; trying again in {Minutes} minutes", CheckInterval.TotalMinutes);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Seals everything when it is time. Returns false while the period for a rollback runs.</summary>
    public async Task<bool> SealAsync(CancellationToken cancellationToken)
    {
        await using var db = dbFactory.CreateSystem();
        var stored = db.UserTokens.AsNoTracking().Where(t => t.LoginProvider == FleetoUserStore.InternalLoginProvider && t.Value != null &&
            (t.Name == SecondFactorSecrets.AuthenticatorKeyName || t.Name == SecondFactorSecrets.RecoveryCodesName));
        if (!secrets.IsSealing)
        {
            // Nothing stored yet (a new instance), or sealed before by an earlier start: there is nothing to go back to.
            if (await stored.AnyAsync(cancellationToken) && !await stored.AnyAsync(t => t.Value!.StartsWith(WebKey.Prefix), cancellationToken) &&
                !await PeriodOverAsync(cancellationToken))
            {
                return false;
            }

            secrets.StartSealing();
        }

        var sealedCount = 0;
        foreach (var token in await stored.Where(t => !t.Value!.StartsWith(WebKey.Prefix) && t.Value != "").ToListAsync(cancellationToken))
        {
            string value;
            try
            {
                value = secrets.Protect(token.Name, token.UserId, secrets.Open(token.Name, token.UserId, token.Value!));
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                logger.LogWarning(ex, "The {Name} of user {UserId} cannot be read and stays as it is", token.Name, token.UserId);
                continue;
            }

            // Only while it is still the value that was read: a code redeemed in between is not brought back.
            sealedCount += await db.UserTokens.Where(t => t.UserId == token.UserId && t.LoginProvider == token.LoginProvider && t.Name == token.Name &&
                                                          t.Value == token.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Value, value), cancellationToken);
        }

        if (sealedCount > 0)
        {
            logger.LogInformation("Sealed {Count} second-factor secret(s) with the web key", sealedCount);
        }

        return true;
    }

    /// <summary>
    /// Whether the period for a rollback has passed. Its start is written once and never again: a time that cannot be read, or that lies ahead
    /// of the clock, ends the period at once instead of keeping the secrets as they were for longer.
    /// </summary>
    private async Task<bool> PeriodOverAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (await settings.GetStringAsync(SettingKeys.WebKeySince, cancellationToken) is { } stored)
        {
            if (!DateTime.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var since) || StoredTimes.IsInFuture(since, now))
            {
                logger.LogWarning("The time web started with its own key cannot be used; the second-factor secrets are sealed now");
                return true;
            }

            return now - since >= SecondFactorSecrets.RollbackPeriod;
        }

        await settings.SetStringAsync(SettingKeys.WebKeySince, now.ToString("O", CultureInfo.InvariantCulture), encrypted: false, null, cancellationToken);
        return false;
    }
}
