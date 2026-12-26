using System.Text.RegularExpressions;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;
using AuditActions = Fleeto.Core.Interfaces.AuditActions;

namespace Fleeto.Web.Services;

/// <param name="ExpiresAt">Null for a deployment token without expiry (0.9.0).</param>
/// <param name="Pending">Deployment tokens: how many endpoints from it wait for approval now, of <paramref name="MaxPending"/>.</param>
public sealed record EnrollmentTokenListItem(Guid Id, string Name, DateTime CreatedAt, DateTime? ExpiresAt, int? MaxUses, int UseCount,
    DateTime? RevokedAt, string Status, string? EndpointHostname = null, EnrollmentTokenKind Kind = EnrollmentTokenKind.Standard,
    int? MaxPending = null, int Pending = 0, bool FirstFormat = false)
{
    /// <summary>A deployment token whose package has to be rebuilt with a new token: the agent still sends it as it is.</summary>
    public bool NeedsReplacement => FirstFormat && Kind == EnrollmentTokenKind.Deployment && RevokedAt is null;
}

/// <summary>The one-line install command per platform, shown once with a new token.</summary>
public sealed record InstallCommands(string Windows, string Linux);

/// <summary>
/// What a package for Intune needs with a deployment token (0.9.0): the install script, which reads the token from token.txt next
/// to it so the token never appears on a command line, the command Intune runs, and the file that tells Intune the agent is installed.
/// </summary>
public sealed record DeploymentPackage(string InstallScript, string InstallCommand, string DetectionPath);

/// <summary>A token that was just created. The plaintext exists only in this object and on the screen, once.</summary>
public sealed record CreatedEnrollmentToken(Guid Id, string Token, InstallCommands? InstallCommands, string? Problem,
    DeploymentPackage? Deployment = null);

/// <summary>Enrollment tokens for a site and the one-line install command that carries one.</summary>
public sealed class EnrollmentService
{
    /// <summary>Lifetimes offered in the UI. Anything else is refused.</summary>
    public static readonly IReadOnlyList<(TimeSpan Lifetime, string Label)> Lifetimes =
    [
        (TimeSpan.FromHours(1), "1 hour"),
        (TimeSpan.FromDays(1), "1 day"),
        (TimeSpan.FromDays(7), "7 days"),
        (TimeSpan.FromDays(30), "30 days")
    ];

    public const int MaxUsesLimit = 10000;

    /// <summary>Lifetime of an "enroll again" token: single use, for one reinstall.</summary>
    public static readonly TimeSpan EnrollAgainLifetime = TimeSpan.FromDays(1);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<EnrollmentService> _logger;

    public EnrollmentService(IFleetoDbContextFactory dbFactory, TimeProvider time, ILogger<EnrollmentService> logger)
    {
        _dbFactory = dbFactory;
        _time = time;
        _logger = logger;
    }

    public async Task<IReadOnlyList<EnrollmentTokenListItem>> ListAsync(Caller caller, Guid siteId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.EndpointsEnroll);
        await using var db = _dbFactory.Create(caller.Scope);
        var now = _time.GetUtcNow().UtcDateTime;
        var tokens = await db.EnrollmentTokens.AsNoTracking()
            .Where(t => t.SiteId == siteId)
            .OrderByDescending(t => t.CreatedAt)
            .Take(200)
            .Select(t => new
            {
                Token = t,
                Hostname = db.Endpoints.Where(e => e.Id == t.EndpointId).Select(e => e.Hostname).FirstOrDefault(),
                Pending = db.Endpoints.Count(e => e.EnrolledWithTokenId == t.Id && e.ApprovalState == EndpointApprovalState.Pending)
            })
            .ToListAsync(cancellationToken);
        return tokens.Select(x => new EnrollmentTokenListItem(x.Token.Id, x.Token.Name, x.Token.CreatedAt, x.Token.ExpiresAt, x.Token.MaxUses,
            x.Token.UseCount, x.Token.RevokedAt,
            x.Token.RevokedAt is not null ? "Revoked"
            : x.Token.IsExpired(now) ? "Expired"
            : x.Token.MaxUses is not null && x.Token.UseCount >= x.Token.MaxUses ? "Used"
            : "Active", x.Hostname, x.Token.Kind, x.Token.MaxPending, x.Pending, x.Token.PublicKey is null)).ToList();
    }

    /// <summary>
    /// Creates a deployment token (0.9.0) for a package that installs the agent by itself, such as a Win32 app in Intune: unlimited uses,
    /// no expiry or one year, and every endpoint that enrolls with it waits for approval. At most <paramref name="maxPending"/> of them
    /// wait at once. Needs "Add endpoints" and the whole site, like any token.
    /// </summary>
    public async Task<ServiceResult<CreatedEnrollmentToken>> CreateDeploymentAsync(Caller caller, Guid siteId, string? name, bool expiresInOneYear,
        int maxPending, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsEnroll))
        {
            return ServiceResult<CreatedEnrollmentToken>.Forbidden();
        }

        var cleanName = ServiceSupport.Clean(name);
        if (cleanName is null || cleanName.Length > 100)
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail("Enter a token name of at most 100 characters, for example Intune Autopilot.");
        }

        if (!EndpointApprovalRules.IsValidMaxPending(maxPending))
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail(
                $"The number of endpoints that may wait for approval must be between {EndpointApprovalRules.MinMaxPending} and {EndpointApprovalRules.MaxMaxPending}.");
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var site = await db.Sites.AsNoTracking().Where(s => s.Id == siteId).Select(s => new { s.Id, s.ClientId, s.Name }).SingleOrDefaultAsync(cancellationToken);
        if (site is not null && !caller.HasWholeSite(site.ClientId, site.Id))
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail(ServiceResult.WholeSiteProblem);
        }

        if (site is null)
        {
            return ServiceResult<CreatedEnrollmentToken>.NotFound("site");
        }

        return await CreateTokenAsync(db, caller, site.ClientId, site.Id, site.Name, null, cleanName,
            expiresInOneYear ? EndpointApprovalRules.DeploymentLifetime : null, null, cancellationToken, EnrollmentTokenKind.Deployment, maxPending);
    }

    /// <summary>
    /// Creates a token and returns its plaintext with the install command. Only the SHA-256 of the secret and the public key that belongs to it are stored; the
    /// token is never logged or written to the audit trail.
    /// </summary>
    /// <param name="maxUses">1 for single use, null for unlimited until expiry, or a number.</param>
    public async Task<ServiceResult<CreatedEnrollmentToken>> CreateAsync(Caller caller, Guid siteId, string? name, TimeSpan lifetime, int? maxUses,
        CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsEnroll))
        {
            return ServiceResult<CreatedEnrollmentToken>.Forbidden();
        }

        var cleanName = ServiceSupport.Clean(name);
        if (cleanName is null || cleanName.Length > 100)
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail("Enter a token name of at most 100 characters, for example the person or batch it is for.");
        }

        if (Lifetimes.All(l => l.Lifetime != lifetime))
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail("Choose an expiry of 1 hour, 1 day, 7 days or 30 days.");
        }

        if (maxUses is < 1 or > MaxUsesLimit)
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail($"The number of uses must be between 1 and {MaxUsesLimit}.");
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var site = await db.Sites.AsNoTracking().Where(s => s.Id == siteId).Select(s => new { s.Id, s.ClientId, s.Name }).SingleOrDefaultAsync(cancellationToken);
        // A token adds endpoints to the site, so it needs the whole site (0.6.0).
        if (site is not null && !caller.HasWholeSite(site.ClientId, site.Id))
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail(ServiceResult.WholeSiteProblem);
        }

        if (site is null)
        {
            return ServiceResult<CreatedEnrollmentToken>.NotFound("site");
        }

        return await CreateTokenAsync(db, caller, site.ClientId, site.Id, site.Name, null, cleanName, lifetime, maxUses, cancellationToken);
    }

    /// <summary>
    /// Creates a single-use "enroll again" token for an existing endpoint (0.2.0): the agent installed with it takes over this
    /// endpoint, with its checks, alerts, notes and history, and the endpoint's earlier certificates are revoked when it enrolls.
    /// For an agent that was offline longer than certificate recovery allows, or a reinstalled machine.
    /// </summary>
    public async Task<ServiceResult<CreatedEnrollmentToken>> CreateForEndpointAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsEnroll))
        {
            return ServiceResult<CreatedEnrollmentToken>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId)
            .Select(e => new { e.Id, e.ClientId, e.SiteId, e.Hostname, e.Source, SiteName = e.Site!.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<CreatedEnrollmentToken>.NotFound("endpoint");
        }

        if (endpoint.Source != EndpointSource.Agent)
        {
            return ServiceResult<CreatedEnrollmentToken>.Fail("This endpoint has no agent. Only endpoints with an agent can be enrolled again.");
        }

        return await CreateTokenAsync(db, caller, endpoint.ClientId, endpoint.SiteId, endpoint.SiteName, endpoint.Id,
            $"Enroll {endpoint.Hostname} again", EnrollAgainLifetime, 1, cancellationToken);
    }

    private async Task<ServiceResult<CreatedEnrollmentToken>> CreateTokenAsync(FleetoDbContext db, Caller caller, Guid clientId, Guid siteId,
        string siteName, Guid? endpointId, string name, TimeSpan? lifetime, int? maxUses, CancellationToken cancellationToken,
        EnrollmentTokenKind kind = EnrollmentTokenKind.Standard, int? maxPending = null)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var (token, id, hash, publicKey) = EnrollmentTokens.Create();
        var row = new EnrollmentToken
        {
            Id = id,
            ClientId = clientId,
            SiteId = siteId,
            EndpointId = endpointId,
            Name = SafeText.Cut(name, 100),
            TokenHash = hash,
            PublicKey = publicKey,
            Kind = kind,
            ExpiresAt = lifetime is { } span ? now + span : null,
            MaxUses = maxUses,
            MaxPending = maxPending,
            CreatedByUserId = caller.UserId,
            CreatedAt = now
        };
        db.EnrollmentTokens.Add(row);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EnrollmentTokenCreated, "EnrollmentToken", id.ToString(), clientId,
            new { SiteId = siteId, Site = siteName, row.Name, Kind = kind.ToString(), row.ExpiresAt, row.MaxUses, row.MaxPending, EndpointId = endpointId }), now));
        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("{Kind} enrollment token {TokenId} created for site {SiteId} (endpoint {EndpointId}) by {UserId}",
            kind, id, siteId, endpointId, caller.UserId);

        var instance = await db.InstanceSettings.AsNoTracking()
            .Select(i => new { i.WebBaseUrl, i.AgentHostName, i.AgentPort })
            .SingleOrDefaultAsync(cancellationToken);
        // Project public columns only: the web role cannot read the encrypted CA key.
        var fingerprint = await db.CertificateAuthorities.AsNoTracking()
            .Where(c => c.RetiredAt == null)
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => c.Fingerprint)
            .FirstOrDefaultAsync(cancellationToken);

        if (instance is null)
        {
            return ServiceResult<CreatedEnrollmentToken>.Ok(new CreatedEnrollmentToken(id, token, null,
                "The instance settings are missing, so no install command can be built. Run fleeto-tool migrate for this instance."));
        }

        if (fingerprint is null)
        {
            return ServiceResult<CreatedEnrollmentToken>.Ok(new CreatedEnrollmentToken(id, token, null,
                "The instance certificate authority does not exist yet because the signer has not started. Start fleeto-signer, then create a new token."));
        }

        return ServiceResult<CreatedEnrollmentToken>.Ok(new CreatedEnrollmentToken(id, token,
            InstallCommand.Build(instance.WebBaseUrl, instance.AgentHostName, instance.AgentPort, token, fingerprint), null,
            kind == EnrollmentTokenKind.Deployment
                ? InstallCommand.BuildDeploymentPackage(instance.WebBaseUrl, instance.AgentHostName, instance.AgentPort, fingerprint)
                : null));
    }

    public async Task<ServiceResult> RevokeAsync(Caller caller, Guid tokenId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsEnroll))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var token = await db.EnrollmentTokens.SingleOrDefaultAsync(t => t.Id == tokenId, cancellationToken);
        if (token is null)
        {
            return ServiceResult.NotFound("enrollment token");
        }

        if (token.EndpointId is null && !caller.HasWholeSite(token.ClientId, token.SiteId))
        {
            return ServiceResult.Fail(ServiceResult.WholeSiteProblem);
        }

        if (token.RevokedAt is not null)
        {
            return ServiceResult.Ok();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        token.RevokedAt = now;
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EnrollmentTokenRevoked, "EnrollmentToken", token.Id.ToString(), token.ClientId,
            new { token.SiteId, token.Name }), now));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }
}

/// <summary>
/// Builds the one-line install command shown once after a token is created, for every platform an agent runs on. It downloads the
/// agent from this instance and installs it with the gateway address, the token and the SHA-256 fingerprint of the instance CA.
/// <para>
/// The Windows command is a PowerShell -Command argument; it is single-quoted (inner quotes doubled) so the elevated PowerShell the
/// command is pasted into does not expand <c>$ErrorActionPreference</c> or <c>$p</c> before the child process sees them; a
/// double-quoted argument would be broken in both Windows PowerShell 5.1 and PowerShell 7. The Linux command is a POSIX shell
/// argument in single quotes, so it contains no single quote of its own.
/// </para>
/// </summary>
public static partial class InstallCommand
{
    /// <summary>The platform directories the instance serves agent binaries for; the same names as in the release manifest.</summary>
    public static readonly IReadOnlyList<string> Platforms = ["windows-amd64", "windows-arm64", "linux-amd64", "linux-arm64"];

    public static InstallCommands Build(string webBaseUrl, string agentHostName, int agentPort, string token, string caFingerprint)
    {
        if (!Uri.TryCreate(webBaseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("https" or "http"))
        {
            throw new ArgumentException("The web base URL is not an absolute http(s) URL.", nameof(webBaseUrl));
        }

        var downloadBase = webBaseUrl.TrimEnd('/') + "/agent/download/";
        if (!DownloadUrlPattern().IsMatch(downloadBase))
        {
            throw new ArgumentException("The web base URL contains characters that are not allowed.", nameof(webBaseUrl));
        }

        if (!HostNamePattern().IsMatch(agentHostName))
        {
            throw new ArgumentException("The agent host name contains characters that are not allowed.", nameof(agentHostName));
        }

        if (agentPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(agentPort));
        }

        if (!TokenPattern().IsMatch(token))
        {
            throw new ArgumentException("The token has an unexpected format.", nameof(token));
        }

        if (!FingerprintPattern().IsMatch(caFingerprint))
        {
            throw new ArgumentException("The CA fingerprint must be 64 hexadecimal characters.", nameof(caFingerprint));
        }

        var server = $"{agentHostName}:{agentPort}";
        var fingerprint = caFingerprint.ToLowerInvariant();
        return new InstallCommands(
            BuildWindows(downloadBase, server, token, fingerprint),
            BuildLinux(downloadBase, server, token, fingerprint));
    }

    private static string BuildWindows(string downloadBase, string server, string token, string fingerprint)
    {
        var inner =
            "$ErrorActionPreference=" + Quote("Stop") + "; " +
            "$a=if ($env:PROCESSOR_ARCHITECTURE -eq " + Quote("ARM64") + ") {" + Quote("arm64") + "} else {" + Quote("amd64") + "}; " +
            "if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(544)) {throw " +
            Quote("Run this in PowerShell as administrator.") + "}; " +
            // A new folder below Program Files, where only administrators can write: in a temp folder that others can write, somebody could
            // replace the program before it runs. New-Item without -Force fails when the folder exists.
            "$d=Join-Path $env:ProgramFiles (" + Quote("Fleeto-install-") + " + [guid]::NewGuid().ToString(" + Quote("N") + ")); " +
            "New-Item -ItemType Directory -Path $d | Out-Null; " +
            "$p=Join-Path $d " + Quote("fleeto-agent.exe") + "; $c=1; " +
            // One argument: a quoted string followed by $a would be two positional arguments.
            "try {Invoke-WebRequest -UseBasicParsing -Uri (" + Quote(downloadBase + "windows-") + " + $a) -OutFile $p; " +
            "& $p install --server " + Quote(server) +
            " --token " + Quote(token) +
            " --ca-fingerprint " + Quote(fingerprint) + "; $c=$LASTEXITCODE} " +
            "finally {Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction SilentlyContinue}; exit $c";

        return "powershell -NoProfile -ExecutionPolicy Bypass -Command '" + inner.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    /// <summary>
    /// The Linux command: it picks the architecture, downloads with curl or wget, and runs the installer from a directory under /opt,
    /// because /tmp is mounted without exec permission on hardened systems. The downloaded file is removed afterwards, whether the
    /// install succeeds or not. It runs through sudo where sudo exists and as is where it does not, such as on Proxmox VE, where
    /// the shell is root and has no sudo; a user who is not root there gets a message instead of a failed install.
    /// </summary>
    private static string BuildLinux(string downloadBase, string server, string token, string fingerprint)
    {
        var inner =
            "set -e; " +
            "if [ \"$(id -u)\" != 0 ]; then echo \"Run this as root or with sudo.\" >&2; exit 1; fi; " +
            "case \"$(uname -m)\" in x86_64) a=amd64;; aarch64|arm64) a=arm64;; *) " +
            "echo \"Fleeto has no Linux agent for $(uname -m).\" >&2; exit 1;; esac; " +
            // Synology DSM has no /opt (0.8.0); everywhere else it exists already.
            "mkdir -p /opt; " +
            "d=$(mktemp -d /opt/.fleeto-install.XXXXXX); " +
            "trap \"rm -rf $d\" EXIT; " +
            "u=\"" + downloadBase + "linux-$a\"; " +
            "if command -v curl >/dev/null; then curl -fsS \"$u\" -o \"$d/fleeto-agent\"; " +
            "else wget -q \"$u\" -O \"$d/fleeto-agent\"; fi; " +
            "chmod 700 \"$d/fleeto-agent\"; " +
            "\"$d/fleeto-agent\" install --server " + server +
            " --token " + token +
            " --ca-fingerprint " + fingerprint;

        return "$(command -v sudo) sh -c '" + inner + "'";
    }

    /// <summary>The file name the install script of a deployment package reads the token from (0.9.0).</summary>
    public const string DeploymentTokenFile = "token.txt";

    /// <summary>The agent executable on Windows, which an Intune detection rule checks for.</summary>
    public const string WindowsAgentPath = @"C:\Program Files\Fleeto\Agent\fleeto-agent.exe";

    /// <summary>
    /// The install script of a package for Intune with a deployment token (0.9.0). It holds no token: it reads token.txt next to it, so
    /// the token never appears on a command line, which Intune writes to its log on the device. It picks the architecture of Windows
    /// itself (Intune runs a Win32 app in 32-bit PowerShell, which reports x86 on a 64-bit or ARM64 Windows), downloads the agent from
    /// this instance and installs it; the exit code of the agent is the exit code of the script, which Intune reports.
    /// </summary>
    public static DeploymentPackage BuildDeploymentPackage(string webBaseUrl, string agentHostName, int agentPort, string caFingerprint)
    {
        // Validates every part as for a one-line command; the token is a placeholder that is never used.
        Build(webBaseUrl, agentHostName, agentPort, "fet2_placeholder_placeholder", caFingerprint);
        var downloadBase = webBaseUrl.TrimEnd('/') + "/agent/download/windows-";
        var script = string.Join("\r\n",
            "# Fleeto agent installation for Intune (Win32 app). Keep token.txt with the deployment token next to this script.",
            "$ErrorActionPreference = 'Stop'",
            "$arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }",
            "$a = if ($arch -eq 'ARM64') { 'arm64' } else { 'amd64' }",
            "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12",
            "# A new folder that only administrators can write; the temp folder of SYSTEM is open to every user of the device.",
            "$d = Join-Path $env:ProgramFiles ('Fleeto-install-' + [guid]::NewGuid().ToString('N'))",
            "New-Item -ItemType Directory -Path $d | Out-Null",
            "$p = Join-Path $d 'fleeto-agent.exe'",
            "$code = 1",
            "try {",
            "  Invoke-WebRequest -UseBasicParsing -Uri (" + Quote(downloadBase) + " + $a) -OutFile $p",
            "  & $p install --server " + Quote($"{agentHostName}:{agentPort}") + " --token-file (Join-Path $PSScriptRoot " + Quote(DeploymentTokenFile) +
            ") --ca-fingerprint " + Quote(caFingerprint.ToLowerInvariant()),
            "  $code = $LASTEXITCODE",
            "} finally {",
            "  Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction SilentlyContinue",
            "}",
            "exit $code",
            string.Empty);
        return new DeploymentPackage(script, "powershell.exe -NoProfile -ExecutionPolicy Bypass -File install.ps1", WindowsAgentPath);
    }

    /// <summary>A PowerShell single-quoted string literal.</summary>
    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    [GeneratedRegex("^[A-Za-z0-9.-]{1,255}$")]
    private static partial Regex HostNamePattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{10,200}$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex FingerprintPattern();

    /// <summary>The download URL ends up in a shell and a PowerShell command, so only plain URL characters are allowed.</summary>
    [GeneratedRegex("^https?://[A-Za-z0-9._~:/?#@!$&*+,;=%()-]{1,2000}$")]
    private static partial Regex DownloadUrlPattern();
}
