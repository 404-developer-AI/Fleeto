using System.Text.RegularExpressions;
using Fleeto.Core.Domain;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Fleeto.StatusPages;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <param name="InstallCommand">The line that installs a new status host, or null in a build without release keys.</param>
/// <param name="LinkCommand">The line that links this instance on the status host, or null until the key exists.</param>
public sealed record StatusHostView(StatusHostSettings Settings, StatusPageLook Look, StatusHostState? State, string? InstallCommand, string? LinkCommand, int PublishedPages);

/// <summary>The status host of the instance and the look of its pages (0.9.0), in Settings, for an admin.</summary>
public sealed partial class StatusHostService
{
    [GeneratedRegex(@"\A(?=.{4,253}\z)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])\z")]
    private static partial Regex HostName();

    [GeneratedRegex(@"\A#[0-9a-f]{6}\z")]
    private static partial Regex Color();

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly SettingsStore _settings;
    private readonly IAuditLog _audit;

    public StatusHostService(IFleetoDbContextFactory dbFactory, SettingsStore settings, IAuditLog audit)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _audit = audit;
    }

    public async Task<StatusHostView> GetAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.StatusHostManage);
        var settings = await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken) ?? new StatusHostSettings();
        await using var db = _dbFactory.Create(caller.Scope);
        // Only the public columns: web has no right to read the private key.
        var key = await db.StatusSigningKeys.AsNoTracking().Where(k => k.RetiredAt == null).Select(k => k.PublicKey).FirstOrDefaultAsync(cancellationToken);
        var instanceId = await db.InstanceSettings.AsNoTracking().Select(i => i.InstanceId).SingleAsync(cancellationToken);
        return new StatusHostView(settings, await _settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook, cancellationToken) ?? new StatusPageLook(),
            await _settings.GetAsync<StatusHostState>(SettingKeys.StatusHostState, cancellationToken) is { } state && state.Fqdn == settings.Fqdn ? state : null,
            InstallLine(settings.Fqdn, TrustedKeys.ReleaseKeys), key is null || !settings.IsComplete ? null
                : $"sudo status-host link --instance {instanceId:D} --key {Convert.ToBase64String(key)} --domain {settings.Domain}",
            await db.StatusPages.CountAsync(p => p.PublishedAt != null && p.DeletedAt == null, cancellationToken));
    }

    /// <summary>
    /// Downloads the script of the status host with its signature, verifies it with the release key that is in this build and only then runs it.
    /// No token: the release is public. It stops at the first step that fails.
    /// </summary>
    internal static string? InstallLine(string fqdn, IReadOnlyList<byte[]> releaseKeys)
    {
        if (releaseKeys.Count == 0)
        {
            return null;
        }

        var key = Ed25519.PublicKeyToPem(releaseKeys[0]).ReplaceLineEndings("\n").Trim().Split('\n');
        var url = $"https://github.com/404-developer-AI/Fleeto/releases/download/status-host-v{StatusProtocol.HostVersion}/status-host.sh";
        return $"cd \"$(mktemp -d)\" && curl -fsSL --proto '=https' -o status-host.sh {url} -o status-host.sh.sig {url}.sig && printf '%s\\n' "
            + string.Join(' ', key.Select(l => $"'{l}'")) + " > release.pub && openssl pkeyutl -verify -rawin -pubin -inkey release.pub -in status-host.sh -sigfile status-host.sh.sig"
            + $" && sudo bash status-host.sh install --version {StatusProtocol.HostVersion}{(fqdn.Length == 0 ? string.Empty : $" --fqdn {fqdn}")}";
    }

    /// <summary>
    /// Asks the workers for a new status key, for when the old one may have leaked. They announce it to the status host with the old one; the
    /// link line does it by hand.
    /// </summary>
    public async Task<ServiceResult> RenewKeyAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.StatusHostManage))
        {
            return ServiceResult.Forbidden();
        }

        await _settings.SetStringAsync(SettingKeys.StatusKeyRenewalAskedAt, DateTime.UtcNow.ToString("O"), false, caller.UserId, cancellationToken);
        await _audit.WriteAsync(caller.Audit(AuditActions.StatusKeyRenewalAsked, "Setting", SettingKeys.StatusHost, null, null), cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>Saves where the pages go. With another status host, or none, the workers take every page off the one before it.</summary>
    public async Task<ServiceResult> SaveHostAsync(Caller caller, string fqdn, string domain, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.StatusHostManage))
        {
            return ServiceResult.Forbidden();
        }

        var next = new StatusHostSettings { Fqdn = fqdn.Trim().ToLowerInvariant(), Domain = domain.Trim().ToLowerInvariant() };
        if (next.Fqdn.Length > 0 || next.Domain.Length > 0)
        {
            if (!HostName().IsMatch(next.Fqdn) || !HostName().IsMatch(next.Domain))
            {
                return ServiceResult.Fail("Enter both names in full, for example status.example.net and uptime.example.be, without https:// and without a path.");
            }

            if (next.Fqdn == next.Domain)
            {
                return ServiceResult.Fail("The domain of the pages cannot be the name of the status host itself. Use another name for the pages.");
            }

            await using var db = _dbFactory.Create(caller.Scope);
            var own = await db.InstanceSettings.AsNoTracking().Select(i => i.Fqdn).SingleAsync(cancellationToken);
            if (next.Fqdn == own || next.Domain == own || next.Fqdn.EndsWith("." + own, StringComparison.Ordinal) || next.Domain.EndsWith("." + own, StringComparison.Ordinal))
            {
                return ServiceResult.Fail("The status host runs outside this instance, so it cannot have the name of the instance.");
            }
        }

        var before = await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken) ?? new StatusHostSettings();
        if (before.Fqdn != next.Fqdn && before.Fqdn.Length > 0)
        {
            // The workers take the pages off every one that was left. Written first, so a failure in between never forgets one; the workers skip the
            // one that is in use.
            await _settings.SetAsync(SettingKeys.StatusHostLeftFor(before.Fqdn), new LeftStatusHost { Fqdn = before.Fqdn, LeftAt = DateTime.UtcNow }, false,
                caller.UserId, cancellationToken);
        }

        await _settings.SetAsync(SettingKeys.StatusHost, next, false, caller.UserId, cancellationToken);
        if (next.Fqdn.Length > 0)
        {
            // In use again: its pages stay.
            foreach (var key in new[] { SettingKeys.StatusHostLeftFor(next.Fqdn), SettingKeys.StatusHostLeft })
            {
                if (await _settings.GetStringAsync(key, cancellationToken) is { Length: > 0 } value && (key != SettingKeys.StatusHostLeft || value == next.Fqdn))
                {
                    await _settings.SetStringAsync(key, string.Empty, false, caller.UserId, cancellationToken);
                }
            }
        }

        await _audit.WriteAsync(caller.Audit(AuditActions.StatusHostChanged, "Setting", SettingKeys.StatusHost, null,
            new { Before = new { before.Fqdn, before.Domain }, After = new { next.Fqdn, next.Domain } }), cancellationToken);
        return ServiceResult.Ok();
    }

    /// <param name="caller">An admin.</param>
    /// <param name="name">The name of the customer on every page.</param>
    /// <param name="accent">A color as #rrggbb.</param>
    /// <param name="logo">A new logo as the browser made it, or null to keep the one there is.</param>
    /// <param name="removeLogo">Publishes the pages without a logo.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    public async Task<ServiceResult> SaveLookAsync(Caller caller, string name, string accent, byte[]? logo, bool removeLogo, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.StatusHostManage))
        {
            return ServiceResult.Forbidden();
        }

        if (!StatusMessageRules.IsLine(name.Trim(), StatusProtocol.MaxName))
        {
            return ServiceResult.Fail($"Enter the name visitors know you by, in at most {StatusProtocol.MaxName} characters.");
        }

        var color = accent.Trim().ToLowerInvariant();
        if (!Color().IsMatch(color))
        {
            return ServiceResult.Fail("Enter the accent color as # and six digits, for example #0f766e.");
        }

        var before = await _settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook, cancellationToken) ?? new StatusPageLook();
        var encoded = before.Logo;
        if (removeLogo)
        {
            encoded = null;
        }
        else if (logo is not null)
        {
            if (LogoImage.Encode(logo) is not { } image)
            {
                return ServiceResult.Fail("This image cannot be used as a logo. Choose a PNG or JPEG file.");
            }

            if (image.Length > StatusProtocol.MaxLogoBytes)
            {
                return ServiceResult.Fail($"The logo is larger than {StatusProtocol.MaxLogoBytes / 1024} KB. Choose a simpler image.");
            }

            encoded = Convert.ToBase64String(image);
        }

        await _settings.SetAsync(SettingKeys.StatusPageLook, new StatusPageLook { Name = name.Trim(), Accent = color, Logo = encoded }, false, caller.UserId, cancellationToken);
        await _audit.WriteAsync(caller.Audit(AuditActions.StatusLookChanged, "Setting", SettingKeys.StatusPageLook, null,
            new { Name = name.Trim(), Accent = color, LogoChanged = encoded != before.Logo }), cancellationToken);
        return ServiceResult.Ok();
    }
}
