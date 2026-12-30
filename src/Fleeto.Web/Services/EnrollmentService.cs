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
/// <param name="ProgramChecked">False in a build without an install key: the command then runs what the web address serves.</param>
public sealed record InstallCommands(string Windows, string Linux, bool ProgramChecked);

/// <summary>
/// What a package for Intune needs with a deployment token (0.9.0): the install script, which reads the token from token.txt next
/// to it so the token never appears on a command line, the command Intune runs, and the file that tells Intune the agent is installed.
/// </summary>
/// <param name="ProgramChecked">As for <see cref="InstallCommands"/>, every time the package runs.</param>
public sealed record DeploymentPackage(string InstallScript, string InstallCommand, string DetectionPath, bool ProgramChecked);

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

        InstallKey? installKey;
        try
        {
            installKey = InstallKey.OfThisBuild();
        }
        catch (FormatException ex)
        {
            // Never a command without the check from a build that was meant to have it.
            _logger.LogError(ex, "The install key of this build cannot be read, so no install command is built");
            return ServiceResult<CreatedEnrollmentToken>.Ok(new CreatedEnrollmentToken(id, token, null,
                "The install key in this build of Fleeto cannot be read, so no install command can be built. Report this to Steaan support."));
        }

        return ServiceResult<CreatedEnrollmentToken>.Ok(new CreatedEnrollmentToken(id, token,
            InstallCommand.Build(instance.WebBaseUrl, instance.AgentHostName, instance.AgentPort, token, fingerprint, installKey), null,
            kind == EnrollmentTokenKind.Deployment
                ? InstallCommand.BuildDeploymentPackage(instance.WebBaseUrl, instance.AgentHostName, instance.AgentPort, fingerprint, installKey)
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
