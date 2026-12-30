using Fleeto.Core.Domain;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Settings;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>
/// The Entra ID sign-in of the instance without its secret (0.5.0).
/// </summary>
/// <param name="RedirectUri">The URI to register as a redirect URI of the app registration.</param>
/// <param name="LinkedUsers">How many users sign in with Entra ID today.</param>
/// <param name="MicrosoftHandlesSecondFactor">Linked users need no Fleeto authenticator code; the tenant is responsible.</param>
public sealed record SignInView(bool Enabled, string TenantId, string ClientId, bool HasClientSecret, DateTime? ClientSecretExpiresAt,
    bool IsComplete, string RedirectUri, int LinkedUsers, bool MicrosoftHandlesSecondFactor = false);

/// <param name="NewClientSecret">A new secret value; blank keeps the stored one.</param>
/// <param name="ClientSecretExpiresOn">The end date of the secret as the app registration shows it (a date, UTC).</param>
/// <param name="MicrosoftHandlesSecondFactor">Leave the second factor of linked users to the tenant (off by default).</param>
public sealed record SignInInput(bool Enabled, string? TenantId, string? ClientId, string? NewClientSecret, DateTime? ClientSecretExpiresOn,
    bool MicrosoftHandlesSecondFactor = false);

/// <summary>
/// Sign-in with Microsoft Entra ID for admins (0.5.0). The client secret is write-only: it is stored encrypted and never
/// returned, and a blank field keeps the stored one. Fleeto never calls Microsoft from here — the workers do that when
/// somebody signs in.
/// </summary>
public sealed class SignInSettingsService
{
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly SettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly INotificationBus _bus;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SignInSettingsService> _logger;

    public SignInSettingsService(IFleetoDbContextFactory dbFactory, SettingsStore settings, TimeProvider time, INotificationBus bus,
        IServiceScopeFactory scopeFactory, ILogger<SignInSettingsService> logger)
    {
        _scopeFactory = scopeFactory;
        _dbFactory = dbFactory;
        _settings = settings;
        _time = time;
        _bus = bus;
        _logger = logger;
    }

    public async Task<SignInView> GetAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.SignInManage);
        var settings = await _settings.GetAsync<EntraSignInSettings>(SettingKeys.EntraSignIn, cancellationToken) ?? new EntraSignInSettings();
        await using var db = _dbFactory.CreateSystem();
        var instance = await InstanceQueries.GetInstanceAsync(db, cancellationToken);
        var linked = await db.Users.AsNoTracking().CountAsync(u => u.EntraObjectId != null, cancellationToken);
        return new SignInView(settings.Enabled, settings.TenantId, settings.ClientId, !string.IsNullOrEmpty(settings.ClientSecret),
            settings.ClientSecretExpiresAt, settings.IsComplete, EntraSignIn.RedirectUri(instance.WebBaseUrl), linked,
            settings.MicrosoftHandlesSecondFactor);
    }

    /// <summary>
    /// Whether the sign-in page offers Entra ID. Read without a caller: the button is visible to everybody who can reach the
    /// sign-in page anyway, and it tells nothing about who has an account.
    /// </summary>
    public async Task<bool> IsEntraOfferedAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _settings.GetAsync<EntraSignInSettings>(SettingKeys.EntraSignIn, cancellationToken);
        return settings?.IsUsable == true;
    }

    public const string SecondFactorProblem =
        "Only an admin can leave the second factor of linked users to Microsoft, or change the tenant while it is. Ask an admin.";

    /// <summary>
    /// Saves the app registration of the sign-in. Turning it on needs a complete configuration. Leaving the second factor of linked users to
    /// Microsoft, or to another tenant or app registration, needs an admin and <paramref name="code"/>; taking it back needs neither.
    /// </summary>
    public async Task<ServiceResult> SaveAsync(Caller caller, SignInInput input, string? code = null, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.SignInManage))
        {
            return ServiceResult.Forbidden();
        }

        var tenantId = ServiceSupport.Clean(input.TenantId);
        if (!MicrosoftIdentity.IsValidTenantId(tenantId))
        {
            return ServiceResult.Fail("Enter the directory (tenant) ID of the app registration, or the tenant domain such as contoso.onmicrosoft.com.");
        }

        var clientId = ServiceSupport.Clean(input.ClientId);
        if (!MicrosoftIdentity.IsValidClientId(clientId))
        {
            return ServiceResult.Fail("Enter the application (client) ID of the app registration. It looks like 00000000-0000-0000-0000-000000000000.");
        }

        if (input.NewClientSecret is { Length: > 1000 })
        {
            return ServiceResult.Fail("The client secret is at most 1000 characters. Copy the secret value, not the secret ID.");
        }

        var current = await _settings.GetAsync<EntraSignInSettings>(SettingKeys.EntraSignIn, cancellationToken) ?? new EntraSignInSettings();
        var secretChanged = !string.IsNullOrWhiteSpace(input.NewClientSecret);
        var secret = secretChanged ? input.NewClientSecret!.Trim() : current.ClientSecret;
        if (string.IsNullOrEmpty(secret))
        {
            return ServiceResult.Fail("Enter the client secret value of the app registration.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var expiresAt = current.ClientSecretExpiresAt;
        if (input.ClientSecretExpiresOn is { } expiresOn)
        {
            // The end of the chosen day, UTC: Entra ID shows the date only.
            expiresAt = DateTime.SpecifyKind(expiresOn.Date, DateTimeKind.Utc).AddDays(1).AddSeconds(-1);
        }

        if (expiresAt is null)
        {
            return ServiceResult.Fail("Enter the end date of the client secret, as shown under Certificates & secrets in the app registration.");
        }

        if (secretChanged && expiresAt <= now)
        {
            return ServiceResult.Fail("The end date of the new client secret has passed. Create a new secret and enter its end date.");
        }

        if (expiresAt > now.AddYears(5))
        {
            return ServiceResult.Fail("Enter the real end date of the client secret; it is at most a few years away.");
        }

        var updated = current with
        {
            Enabled = input.Enabled,
            TenantId = tenantId!,
            ClientId = clientId!,
            CredentialType = EntraCredentialType.ClientSecret,
            ClientSecret = secret,
            ClientSecretExpiresAt = expiresAt,
            MicrosoftHandlesSecondFactor = input.MicrosoftHandlesSecondFactor
        };

        if (updated.Enabled && !updated.IsComplete)
        {
            return ServiceResult.Fail("Fill in the tenant, the client id and the client secret before switching the sign-in on.");
        }

        if (updated.MicrosoftHandlesSecondFactor &&
            (!current.MicrosoftHandlesSecondFactor || updated.TenantId != current.TenantId || updated.ClientId != current.ClientId))
        {
            if (!caller.IsAdmin)
            {
                return ServiceResult.Fail(SecondFactorProblem);
            }

            if (await FreshTotp.VerifyAsync(_scopeFactory, caller, code, "Leaving the second factor to Microsoft", _time.GetUtcNow()) is { } codeProblem)
            {
                return ServiceResult.Fail(codeProblem);
            }
        }

        await using var db = _dbFactory.CreateSystem();
        var sessionsEnded = 0;
        List<Guid> linkedUsers = [];
        // The setting and the new stamps are one change: a sign-in sees both or neither.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await _settings.WriteEncryptedAsync(db, SettingKeys.EntraSignIn, updated, caller.UserId, cancellationToken);
        if (current.MicrosoftHandlesSecondFactor && !updated.MicrosoftHandlesSecondFactor)
        {
            // Sessions that came in without a Fleeto code because the tenant was trusted must not outlive that trust: a new
            // security stamp ends them within the validation interval, and the next sign-in asks the code again. Their remote
            // session connections end at once (0.9.0).
            linkedUsers = await db.Users.AsNoTracking().Where(u => u.EntraObjectId != null).Select(u => u.Id).ToListAsync(cancellationToken);
            sessionsEnded = await db.Database.ExecuteSqlRawAsync(
                "UPDATE \"AspNetUsers\" SET \"SecurityStamp\" = upper(replace(gen_random_uuid()::text, '-', '')), " +
                "\"ConcurrencyStamp\" = gen_random_uuid()::text WHERE \"EntraObjectId\" IS NOT NULL", cancellationToken);
            await AccessChanges.RevokeAllAsync(db, linkedUsers, now, cancellationToken);
        }

        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(secretChanged ? AuditActions.CredentialChanged : AuditActions.SignInConfigured,
            "Setting", SettingKeys.EntraSignIn, null,
            new
            {
                updated.Enabled,
                updated.TenantId,
                updated.ClientId,
                SecretChanged = secretChanged,
                updated.ClientSecretExpiresAt,
                updated.MicrosoftHandlesSecondFactor,
                SessionsEnded = sessionsEnded
            }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await AccessChanges.PublishAsync(_bus, _logger, linkedUsers, cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>Turns the sign-in off without touching the configuration, and on again when it is complete.</summary>
    public async Task<ServiceResult> SetEnabledAsync(Caller caller, bool enabled, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.SignInManage))
        {
            return ServiceResult.Forbidden();
        }

        var current = await _settings.GetAsync<EntraSignInSettings>(SettingKeys.EntraSignIn, cancellationToken);
        if (current is null || !current.IsComplete)
        {
            return ServiceResult.Fail("Configure the tenant, the client id and the client secret before switching the sign-in on.");
        }

        if (current.Enabled == enabled)
        {
            return ServiceResult.Ok();
        }

        var updated = current with { Enabled = enabled };
        await _settings.SetAsync(SettingKeys.EntraSignIn, updated, encrypted: true, caller.UserId, cancellationToken);
        var now = _time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateSystem();
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.SignInConfigured, "Setting", SettingKeys.EntraSignIn, null,
            new { Enabled = enabled }), now));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }
}
