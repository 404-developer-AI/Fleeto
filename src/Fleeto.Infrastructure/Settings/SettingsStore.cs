using System.Text.Json;
using System.Text.Json.Serialization;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Settings;

/// <summary>Setting keys shared between web (writes) and workers (reads).</summary>
public static class SettingKeys
{
    /// <summary><see cref="SmtpSettings"/>, encrypted.</summary>
    public const string Smtp = "email.smtp";

    /// <summary><see cref="EmailProvider"/> name, plain. Missing means SMTP.</summary>
    public const string EmailProvider = "email.provider";

    /// <summary><see cref="GraphMailSettings"/>, encrypted (client secret or certificate private key).</summary>
    public const string Graph = "email.graph";

    /// <summary>
    /// Prefix of the expiry warnings already sent per credential: "&lt;expiry, ISO 8601&gt;|&lt;stage&gt;", so a renewed credential
    /// starts over.
    /// </summary>
    public const string CredentialWarningPrefix = "credentials.warned.";

    /// <summary><see cref="Identity.EntraSignInSettings"/>, encrypted (client secret). Sign-in with Entra ID (0.5.0).</summary>
    public const string EntraSignIn = "auth.entra";

    /// <summary>When web first started with its own key (0.9.1); it seals the second-factor secrets a day later.</summary>
    public const string WebKeySince = "auth.web-key-since";

    /// <summary><see cref="BackupSettings"/>, encrypted (contains storage credentials).</summary>
    public const string Backup = "backup.settings";

    /// <summary>ISO 8601 UTC time a technician asked for a backup now; the workers pick it up.</summary>
    public const string BackupRequestedAt = "backup.requested-at";

    /// <summary>Last evaluated <see cref="Core.Domain.LicenseState"/>, to detect transitions.</summary>
    public const string LicenseLastState = "license.last-state";

    /// <summary><see cref="SecurityMonitorSettings"/>, plain (0.7.0). Missing means the defaults.</summary>
    public const string SecurityMonitor = "security.monitor";

    /// <summary><see cref="CrowdSecFeedSettings"/>, encrypted (the password of the Console integration).</summary>
    public const string CrowdSecFeed = "security.crowdsec";

    /// <summary><see cref="Core.Domain.QueryStatistics"/>, plain: the costliest statements for instance health (0.6.0).</summary>
    public const string InstanceHealthQueries = "instance-health.queries";

    /// <summary>Days of raw check results to keep when TimescaleDB is not installed. Default 30.</summary>
    public const string RetentionCheckResultsDays = "retention.check-results-days";

    /// <summary>Months ended vulnerability findings are kept (0.8.0). A plain integer; missing means 13.</summary>
    public const string RetentionEndedVulnerabilitiesMonths = "retention.ended-vulnerabilities-months";

    /// <summary>Months resolved alerts are kept (0.9.1). A plain integer; missing means <see cref="Core.Domain.AlertRetention.DefaultMonths"/>.</summary>
    public const string RetentionResolvedAlertsMonths = "retention.resolved-alerts-months";

    /// <summary>The schedule of the end-of-life report (0.8.0), an <see cref="Core.Domain.EndOfLifeSchedule"/> as JSON; missing means the default.</summary>
    public const string EndOfLifeSchedule = "end-of-life.schedule";

    /// <summary>Months before its end of life an endpoint counts as ending soon (0.8.0). A plain integer; missing means 6.</summary>
    public const string EndOfLifePeriodMonths = "end-of-life.period-months";

    /// <summary>
    /// Endpoint count above which starting a script emails every admin (0.2.1). A plain integer; 0 never notifies.
    /// Missing means <see cref="Core.Entities.ScriptRules.DefaultAdminNoticeAbove"/>.
    /// </summary>
    public const string JobAdminNoticeAbove = "jobs.admin-notice-above";

    /// <summary>
    /// Which patch management the instance works with (0.9.0), plain <c>Action1</c> or <c>Fleeto</c>; missing means Action1. Read with
    /// <see cref="Services.PatchManagers"/>.
    /// </summary>
    public const string PatchManager = Core.Domain.PatchManagement.SettingKey;

    /// <summary><see cref="StatusHostSettings"/>, plain (0.9.0). Missing means no status host.</summary>
    public const string StatusHost = "status-pages.host";

    /// <summary><see cref="StatusPageLook"/>, plain (0.9.0).</summary>
    public const string StatusPageLook = "status-pages.look";

    /// <summary><see cref="StatusHostState"/>, plain (0.9.0), written by the workers.</summary>
    public const string StatusHostState = "status-pages.state";

    /// <summary>ISO 8601 UTC time an update of Fleeto was announced on the status pages (0.9.0); empty once its end was announced.</summary>
    public const string StatusUpdateAnnouncedAt = "status-pages.update-announced-at";

    /// <summary>When an admin asked for a new status key (0.9.0), plain. The workers make it and empty this.</summary>
    public const string StatusKeyRenewalAskedAt = "status-pages.key-renewal-asked-at";

    /// <summary>
    /// The name of a status host this instance no longer uses, plain, as 0.9.0 wrote it: one name, so a second one replaced it. Still read, so
    /// a host that was left before the update is not forgotten; new ones get <see cref="StatusHostLeftFor"/>.
    /// </summary>
    public const string StatusHostLeft = "status-pages.host-left";

    /// <summary>The start of the keys of <see cref="StatusHostLeftFor"/>.</summary>
    public const string StatusHostLeftPrefix = StatusHostLeft + ":";

    /// <summary>
    /// One row per status host this instance no longer uses (0.9.1), <see cref="LeftStatusHost"/>, plain. The workers take the pages off it and
    /// empty the row. The key holds a hash, because a host name can be longer than a key.
    /// </summary>
    public static string StatusHostLeftFor(string fqdn) => StatusHostLeftPrefix + Fleeto.StatusPages.StatusProtocol.HashOf(fqdn);
}

/// <summary>A status host this instance no longer uses, and since when (0.9.1).</summary>
public sealed record LeftStatusHost
{
    public string Fqdn { get; init; } = string.Empty;
    public DateTime LeftAt { get; init; }
}

/// <summary>The status host and the domain of the pages (0.9.0, STATUS-PAGES.md).</summary>
public sealed record StatusHostSettings
{
    /// <summary>The name of the status host itself; messages go there.</summary>
    public string Fqdn { get; init; } = string.Empty;

    /// <summary>The domain of the customer the pages are under.</summary>
    public string Domain { get; init; } = string.Empty;

    [JsonIgnore]
    public bool IsComplete => Fqdn.Length > 0 && Domain.Length > 0;
}

/// <summary>The name, logo and accent color of the customer on every status page.</summary>
public sealed record StatusPageLook
{
    public const string DefaultAccent = "#0f766e";

    public string Name { get; init; } = string.Empty;
    public string Accent { get; init; } = DefaultAccent;

    /// <summary>PNG in base64, encoded again by web.</summary>
    public string? Logo { get; init; }
}

/// <summary>What the workers know of the status host. Its version and formats are its own word.</summary>
public sealed record StatusHostState
{
    /// <summary>The status host all of this is about; with another one it starts again.</summary>
    public string Fqdn { get; init; } = string.Empty;

    public DateTime? LastSuccessAt { get; init; }
    public DateTime? FailingSince { get; init; }
    public string? Problem { get; init; }
    public string? Version { get; init; }
    public IReadOnlyList<int> Formats { get; init; } = [];

    /// <summary>The last measurement of the status host that is stored here; it drops everything up to it.</summary>
    public long StoredMeasurement { get; init; }

    /// <summary>
    /// A hash of the pages and addresses the status host has, to see without a license that a user withdrew one. Only a hash: the address of
    /// a client page is a secret.
    /// </summary>
    public string? PagesHash { get; init; }
}

public enum SmtpSecurity
{
    None,
    StartTls,
    Tls
}

/// <summary>Outgoing mail server. The password is write-only in the UI and never returned.</summary>
public sealed record SmtpSettings
{
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 587;
    public SmtpSecurity Security { get; init; } = SmtpSecurity.StartTls;
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string FromAddress { get; init; } = string.Empty;
    public string FromName { get; init; } = "Fleeto";
}

/// <summary>How email leaves the instance (0.2.0).</summary>
public enum EmailProvider
{
    Smtp,
    /// <summary>Microsoft Graph <c>sendMail</c>. SMTP, when configured as well, is used while the Graph credential has expired.</summary>
    MicrosoftGraph
}

public enum GraphCredentialType
{
    ClientSecret,
    /// <summary>A certificate created by Fleeto; only its public part leaves the instance.</summary>
    Certificate
}

/// <summary>
/// Microsoft Graph email: an app registration with the <c>Mail.Send</c> application permission, limited to the sending mailbox
/// by an Exchange application access policy. Secrets and the certificate private key are write-only in the UI.
/// </summary>
public sealed record GraphMailSettings
{
    public string TenantId { get; init; } = string.Empty;
    public string ClientId { get; init; } = string.Empty;
    public string SenderAddress { get; init; } = string.Empty;
    public GraphCredentialType CredentialType { get; init; } = GraphCredentialType.ClientSecret;

    public string? ClientSecret { get; init; }

    /// <summary>The end date entered with the secret; Entra ID does not reveal it to the application.</summary>
    public DateTime? ClientSecretExpiresAt { get; init; }

    /// <summary>The certificate in use: PKCS#12 without password, base64. Protected by the settings encryption.</summary>
    public string? CertificatePfx { get; init; }
    public string? CertificateThumbprint { get; init; }
    public DateTime? CertificateExpiresAt { get; init; }

    /// <summary>A new certificate that waits until the admin has uploaded it to the app registration and switches to it.</summary>
    public string? PendingCertificatePfx { get; init; }
    public string? PendingCertificateThumbprint { get; init; }
    public DateTime? PendingCertificateExpiresAt { get; init; }

    /// <summary>The expiry of the credential that is used to sign in, or null when there is none.</summary>
    [JsonIgnore]
    public DateTime? CredentialExpiresAt => CredentialType == GraphCredentialType.Certificate
        ? CertificatePfx is null ? null : CertificateExpiresAt
        : string.IsNullOrEmpty(ClientSecret) ? null : ClientSecretExpiresAt;

    /// <summary>All values needed to request a token are present.</summary>
    [JsonIgnore]
    public bool IsComplete => !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(ClientId) &&
                              !string.IsNullOrWhiteSpace(SenderAddress) && CredentialExpiresAt is not null;
}

public enum BackupDestinationType
{
    /// <summary>No off-VPS destination: the dashboard shows a warning.</summary>
    None,
    /// <summary>S3-compatible object storage in the EU, write-only credentials.</summary>
    S3,
    /// <summary>A directory (local development, or a mounted remote file system).</summary>
    Directory
}

/// <summary>Backup destination and the backup public key. The backup private key never reaches the instance.</summary>
/// <summary>
/// The security monitor (0.7.0): whether it blocks attacking addresses by itself. Off, it still opens incidents and notifies, and
/// an admin blocks by hand.
/// </summary>
public sealed record SecurityMonitorSettings(bool AutomaticBlocking = true);

/// <summary>
/// A firewall integration of the CrowdSec Console (0.7.0): its id and the Basic Auth credentials the Console shows once. The address
/// is always <see cref="Core.Domain.IpFeeds.CrowdSecContentUrl"/>, so an admin cannot point the workers anywhere else.
/// </summary>
public sealed record CrowdSecFeedSettings(string IntegrationId, string Username, string Password);

public sealed record BackupSettings
{
    public BackupDestinationType DestinationType { get; init; } = BackupDestinationType.None;
    public string? S3Endpoint { get; init; }
    public string? S3Region { get; init; }
    public string? S3Bucket { get; init; }
    public string? S3Prefix { get; init; }
    public string? S3AccessKeyId { get; init; }
    public string? S3SecretAccessKey { get; init; }
    public string? DirectoryPath { get; init; }

    /// <summary>"fleeto-backup-pub:&lt;base64&gt;", see <see cref="BackupCipher.EncodePublicKey"/>.</summary>
    public string PublicKey { get; init; } = string.Empty;

    /// <summary>Hour of the nightly backup, UTC.</summary>
    public int ScheduleHourUtc { get; init; } = 2;

    /// <summary>The longest description of backups made outside Fleeto.</summary>
    public const int MaxExternalDescriptionLength = 300;

    /// <summary>
    /// How the instance is backed up outside Fleeto, for example "Veeam, daily image of the VPS" (0.6.0). Set only with
    /// <see cref="BackupDestinationType.None"/>: Fleeto then makes no backups of its own and instance health counts the backups as
    /// handled. A separate field rather than a destination type, so a release before it still reads the setting (as None).
    /// </summary>
    public string? ExternalDescription { get; init; }

    /// <summary>True when the backups are made outside Fleeto.</summary>
    [JsonIgnore]
    public bool IsExternal => DestinationType == BackupDestinationType.None && !string.IsNullOrWhiteSpace(ExternalDescription);
}

/// <summary>Typed access to <see cref="Setting"/> rows. Encrypted values are bound to their key.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly TimeProvider _time;

    public SettingsStore(IFleetoDbContextFactory dbFactory, ISecretProtector protector, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _time = time;
    }

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
    {
        var text = await GetStringAsync(key, cancellationToken);
        return text is null ? null : JsonSerializer.Deserialize<T>(text, JsonOptions);
    }

    public Task SetAsync<T>(string key, T value, bool encrypted, Guid? userId, CancellationToken cancellationToken = default) where T : class =>
        SetStringAsync(key, JsonSerializer.Serialize(value, JsonOptions), encrypted, userId, cancellationToken);

    public async Task<string?> GetStringAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var db = _dbFactory.CreateSystem();
        var setting = await db.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (setting is null)
        {
            return null;
        }

        return setting.IsEncrypted ? _protector.Unprotect(SecretPurposes.Settings, setting.Value, "Settings|" + key) : setting.Value;
    }

    public async Task SetStringAsync(string key, string value, bool encrypted, Guid? userId, CancellationToken cancellationToken = default)
    {
        await using var db = _dbFactory.CreateSystem();
        var now = _time.GetUtcNow().UtcDateTime;
        var stored = encrypted ? _protector.Protect(SecretPurposes.Settings, value, "Settings|" + key) : value;
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (setting is null)
        {
            db.Settings.Add(new Setting { Key = key, Value = stored, IsEncrypted = encrypted, UpdatedAt = now, UpdatedByUserId = userId });
        }
        else
        {
            setting.Value = stored;
            setting.IsEncrypted = encrypted;
            setting.UpdatedAt = now;
            setting.UpdatedByUserId = userId;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Writes an encrypted setting in a context of the caller, who saves it together with what belongs to it. The caller holds a transaction
    /// when more than one save belongs together.
    /// </summary>
    public async Task WriteEncryptedAsync<T>(FleetoDbContext db, string key, T value, Guid? userId, CancellationToken cancellationToken) where T : class
    {
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (setting is null)
        {
            setting = new Setting { Key = key };
            db.Settings.Add(setting);
        }

        setting.Value = _protector.Protect(SecretPurposes.Settings, JsonSerializer.Serialize(value, JsonOptions), "Settings|" + key);
        setting.IsEncrypted = true;
        setting.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        setting.UpdatedByUserId = userId;
    }

    /// <summary>Writes a plain setting in a context of the caller, who saves it together with what belongs to it.</summary>
    public static async Task WriteAsync<T>(FleetoDbContext db, string key, T value, DateTime now, CancellationToken cancellationToken) where T : class
    {
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (setting is null)
        {
            setting = new Setting { Key = key };
            db.Settings.Add(setting);
        }

        setting.Value = JsonSerializer.Serialize(value, JsonOptions);
        setting.IsEncrypted = false;
        setting.UpdatedAt = now;
        setting.UpdatedByUserId = null;
    }
}
