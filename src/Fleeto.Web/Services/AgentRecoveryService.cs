using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>What the Recover agent dialog offers for one endpoint: per service null when it can be restarted, otherwise why not.</summary>
public sealed record AgentRecoveryOptions(Guid EndpointId, string Hostname, string? AgentProblem, string? WatchdogProblem);

/// <summary>
/// Recover agent (0.9.0, decided 2026-11-30): a user with "Recover agents" restarts the Fleeto agent or the Fleeto watchdog of a managed
/// endpoint, and the other service does it. It is a signed job like every other (<see cref="JobType.RecoverAgent"/>,
/// <see cref="JobType.RecoverWatchdog"/>); fleeto-signer checks the permission, the groups, the tier, the version and the rate again.
/// </summary>
public sealed class AgentRecoveryService
{
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly LicenseService _licenses;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;

    public AgentRecoveryService(IFleetoDbContextFactory dbFactory, LicenseService licenses, INotificationBus bus, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _licenses = licenses;
        _bus = bus;
        _time = time;
    }

    public async Task<ServiceResult<AgentRecoveryOptions>> GetOptionsAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsRecover))
        {
            return ServiceResult<AgentRecoveryOptions>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await LoadAsync(db, endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<AgentRecoveryOptions>.NotFound("endpoint");
        }

        if (await NotManagedAsync(db, endpoint, cancellationToken) is { } notManaged)
        {
            return ServiceResult<AgentRecoveryOptions>.Fail(notManaged);
        }

        return ServiceResult<AgentRecoveryOptions>.Ok(new AgentRecoveryOptions(endpoint.Id, endpoint.Hostname,
            Problem(endpoint, AgentComponent.Agent), Problem(endpoint, AgentComponent.Watchdog)));
    }

    /// <summary>Asks the other service to restart <paramref name="restarted"/>. Returns the id of the job, whose output tells how it went.</summary>
    public async Task<ServiceResult<Guid>> RecoverAsync(Caller caller, Guid endpointId, AgentComponent restarted, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsRecover))
        {
            return ServiceResult<Guid>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await LoadAsync(db, endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<Guid>.NotFound("endpoint");
        }

        if (await NotManagedAsync(db, endpoint, cancellationToken) is { } notManaged)
        {
            return ServiceResult<Guid>.Fail(notManaged);
        }

        if (Problem(endpoint, restarted) is { } problem)
        {
            return ServiceResult<Guid>.Fail(problem);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var type = AgentRecoveryRules.JobTypeFor(restarted);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var since = now - AgentRecoveryRules.RateWindow;
        var recent = await db.Jobs.AsNoTracking()
            .Where(j => j.EndpointId == endpoint.Id && (j.Type == JobType.RecoverAgent || j.Type == JobType.RecoverWatchdog))
            .Where(j => j.CreatedAt > since || ((j.State == JobState.PendingSignature || j.State == JobState.Queued) && j.Type == type))
            .Select(j => new { j.Type, j.State, j.CreatedAt })
            .ToListAsync(cancellationToken);
        if (recent.Any(j => j.Type == type && j.State is JobState.PendingSignature or JobState.Queued))
        {
            return ServiceResult<Guid>.Fail(type == JobType.RecoverAgent
                ? "A recovery of the agent is already on its way to this endpoint. Its result is on the Jobs tab."
                : "A recovery of the watchdog is already on its way to this endpoint. Its result is on the Jobs tab.");
        }

        if (recent.Count(j => j.CreatedAt > since) >= AgentRecoveryRules.MaxPerWindow)
        {
            return ServiceResult<Guid>.Fail("This endpoint was recovered 3 times in the last minute, the most Fleeto allows. Wait a minute and try again.");
        }

        var job = new Job
        {
            Id = Guid.NewGuid(),
            ClientId = endpoint.ClientId,
            EndpointId = endpoint.Id,
            BatchId = Guid.NewGuid(),
            Type = type,
            ScriptName = AgentRecoveryRules.JobName(type),
            TimeoutSeconds = AgentRecoveryRules.TimeoutSeconds,
            MaxOutputBytes = AgentRecoveryRules.MaxOutputBytes,
            RunAs = JobRunAs.Service,
            CreatedAt = now,
            ValidUntil = now + AgentRecoveryRules.Validity,
            InitiatedByUserId = caller.UserId,
            InitiatedByName = caller.Name.Length <= 200 ? caller.Name : caller.Name[..200]
        };
        db.Jobs.Add(job);
        db.SigningRequests.Add(new SigningRequest
        {
            Id = Guid.NewGuid(),
            ClientId = endpoint.ClientId,
            Kind = SigningRequestKind.Job,
            SubjectId = job.Id,
            Payload = [],
            RequestedBy = "web:" + (caller.IpAddress ?? "unknown"),
            CreatedAt = now
        });
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.JobCreated, "Job", job.Id.ToString(), endpoint.ClientId, new
        {
            endpoint.Hostname,
            EndpointId = endpoint.Id,
            Type = type.ToString(),
            job.ScriptName,
            job.ValidUntil
        }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await _bus.PublishAsync(NotificationChannels.Jobs, endpoint.Id.ToString(), cancellationToken);
        return ServiceResult<Guid>.Ok(job.Id);
    }

    private sealed record RecoveryEndpoint(Guid Id, Guid ClientId, string Hostname, EndpointTier Tier, EndpointSource Source, bool IsOnline,
        string AgentVersion, bool WatchdogOnline, string WatchdogVersion);

    private static Task<RecoveryEndpoint?> LoadAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken) =>
        db.Endpoints.AsNoTracking()
            .Where(e => e.Id == endpointId)
            .Select(e => new RecoveryEndpoint(e.Id, e.ClientId, e.Hostname, e.Tier, e.Source, e.IsOnline, e.AgentVersion, e.WatchdogOnline, e.WatchdogVersion))
            .SingleOrDefaultAsync(cancellationToken);

    private async Task<string?> NotManagedAsync(FleetoDbContext db, RecoveryEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (endpoint.Source != EndpointSource.Agent)
        {
            return "This endpoint has no Fleeto agent.";
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        return TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed
            ? "Fleeto recovers the agent of managed endpoints only. Switch the endpoint to managed first."
            : null;
    }

    private static string? Problem(RecoveryEndpoint endpoint, AgentComponent restarted) =>
        AgentRecoveryRules.Problem(restarted, endpoint.IsOnline, endpoint.AgentVersion, endpoint.WatchdogOnline, endpoint.WatchdogVersion,
            !string.IsNullOrEmpty(endpoint.WatchdogVersion));
}
