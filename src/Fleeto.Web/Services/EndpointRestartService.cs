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

/// <summary>The open restart of an endpoint (0.9.0, Restart later), as the mark behind its host name shows it.</summary>
public sealed record PlannedRestartView(Guid Id, DateTime DueAt, string RequestedByName, EndpointRestartState State, string? Reason);

/// <summary>What the dialogs of Restart now and Restart later say about the endpoint.</summary>
/// <param name="NowProblem">Why Restart now is not possible at this moment, or null.</param>
/// <param name="AtOnce">False for an agent that still gives its minute of notice before Restart now.</param>
/// <param name="Installing">An installation of updates by Fleeto runs on the endpoint.</param>
public sealed record EndpointRestartOptions(Guid EndpointId, string Hostname, string LoggedOnUser, bool IsProxmox, bool Installing, bool AtOnce,
    string? NowProblem, PlannedRestartView? Planned);

/// <summary>
/// Restart now and Restart later (0.9.0): a user with "Restart endpoints" restarts a managed endpoint at once, as a signed job, or plans a
/// restart that the workers start at its time. fleeto-signer checks the permission, the groups and the tier again, for a planned restart at
/// the moment it starts.
/// </summary>
public sealed class EndpointRestartService
{
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly LicenseService _licenses;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger<EndpointRestartService> _logger;

    public EndpointRestartService(IFleetoDbContextFactory dbFactory, LicenseService licenses, INotificationBus bus, TimeProvider time,
        ILogger<EndpointRestartService> logger)
    {
        _dbFactory = dbFactory;
        _licenses = licenses;
        _bus = bus;
        _time = time;
        _logger = logger;
    }

    /// <summary>The open restarts of these endpoints, for the endpoint list and the endpoint detail.</summary>
    internal static Task<Dictionary<Guid, PlannedRestartView>> OpenAsync(FleetoDbContext db, IReadOnlyList<Guid> endpointIds,
        CancellationToken cancellationToken) =>
        db.EndpointRestarts.AsNoTracking().Where(r => r.ClosedAt == null && endpointIds.Contains(r.EndpointId))
            .ToDictionaryAsync(r => r.EndpointId, r => new PlannedRestartView(r.Id, r.DueAt, r.RequestedByName, r.State, r.Reason), cancellationToken);

    public async Task<ServiceResult<EndpointRestartOptions>> GetOptionsAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsRestart))
        {
            return ServiceResult<EndpointRestartOptions>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await LoadAsync(db, endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<EndpointRestartOptions>.NotFound("endpoint");
        }

        if (await ProblemAsync(db, endpoint, cancellationToken) is { } problem)
        {
            return ServiceResult<EndpointRestartOptions>.Fail(problem);
        }

        var installing = await db.Jobs.AnyAsync(j => j.EndpointId == endpointId && j.Type == JobType.PatchInstall && j.State == JobState.Running, cancellationToken);
        return ServiceResult<EndpointRestartOptions>.Ok(new EndpointRestartOptions(endpoint.Id, endpoint.Hostname, endpoint.LoggedOnUser,
            RemoteSessionRules.IsProxmox(endpoint.OsPlatform, endpoint.OsName), installing, RestartRules.AgentRestartsAtOnce(endpoint.AgentVersion),
            OfflineProblem(endpoint), (await OpenAsync(db, [endpointId], cancellationToken)).GetValueOrDefault(endpointId)));
    }

    /// <summary>Restarts the endpoint now. Returns the id of the job, which succeeds once the endpoint is back.</summary>
    public async Task<ServiceResult<Guid>> RestartNowAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsRestart))
        {
            return ServiceResult<Guid>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        // One at a time per endpoint, so two people who restart it at the same moment restart it once.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockAsync(db, endpointId, cancellationToken);
        var endpoint = await LoadAsync(db, endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<Guid>.NotFound("endpoint");
        }

        if ((await ProblemAsync(db, endpoint, cancellationToken) ?? OfflineProblem(endpoint)) is { } problem)
        {
            return ServiceResult<Guid>.Fail(problem);
        }

        if (await db.Jobs.AnyAsync(j => j.EndpointId == endpointId && j.Type == JobType.Restart &&
                                        (j.State == JobState.PendingSignature || j.State == JobState.Queued), cancellationToken))
        {
            return ServiceResult<Guid>.Fail("A restart is already on its way to this endpoint. Its result is on the Jobs tab.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = Guid.NewGuid(), Type = JobType.Restart,
            ScriptName = RestartRules.JobName, TimeoutSeconds = RestartRules.TimeoutSeconds(null), MaxOutputBytes = RestartRules.MaxOutputBytes,
            RunAs = JobRunAs.Service, CreatedAt = now, ValidUntil = now + RestartRules.NowValidity, InitiatedByUserId = caller.UserId,
            InitiatedByName = Name(caller)
        };
        db.Jobs.Add(job);
        db.SigningRequests.Add(new SigningRequest
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, Kind = SigningRequestKind.Job, SubjectId = job.Id, Payload = [],
            RequestedBy = "web:" + (caller.IpAddress ?? "unknown"), CreatedAt = now
        });
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.JobCreated, "Job", job.Id.ToString(), endpoint.ClientId,
            new { endpoint.Hostname, EndpointId = endpoint.Id, Type = job.Type.ToString(), job.ScriptName, job.ValidUntil }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await PublishAsync(NotificationChannels.Jobs, endpointId);
        return ServiceResult<Guid>.Ok(job.Id);
    }

    /// <summary>Plans a restart. A failed one that was still shown makes way for it; one that still waits has to be cancelled first.</summary>
    public async Task<ServiceResult> PlanAsync(Caller caller, Guid endpointId, DateTime dueAtUtc, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsRestart))
        {
            return ServiceResult.Forbidden();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (dueAtUtc.Kind != DateTimeKind.Utc || dueAtUtc <= now)
        {
            return ServiceResult.Fail("This time has passed. Choose a later one.");
        }

        if (dueAtUtc > now + RestartRules.MaxPlanAhead)
        {
            return ServiceResult.Fail($"A restart can be planned at most {RestartRules.MaxPlanAhead.Days} days ahead. Choose an earlier time.");
        }

        await using var db = _dbFactory.Create(caller.Scope);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockAsync(db, endpointId, cancellationToken);
        var endpoint = await LoadAsync(db, endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult.NotFound("endpoint");
        }

        if (await ProblemAsync(db, endpoint, cancellationToken) is { } problem)
        {
            return ServiceResult.Fail(problem);
        }

        await db.EndpointRestarts.Where(r => r.EndpointId == endpointId && r.State == EndpointRestartState.Failed)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, EndpointRestartState.Cancelled).SetProperty(r => r.ClosedAt, now), cancellationToken);
        if (await db.EndpointRestarts.AnyAsync(r => r.EndpointId == endpointId && r.ClosedAt == null, cancellationToken))
        {
            return ServiceResult.Fail("A restart is already planned for this endpoint. Cancel it first to choose another time.");
        }

        var restart = new EndpointRestart
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, DueAt = dueAtUtc, RequestedByUserId = caller.UserId,
            RequestedByName = Name(caller), RequestedAt = now
        };
        db.EndpointRestarts.Add(restart);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EndpointRestartPlanned, "Endpoint", endpoint.Id.ToString(), endpoint.ClientId,
            new { endpoint.Hostname, RestartId = restart.Id, restart.DueAt }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await PublishAsync(NotificationChannels.EndpointStatus, endpointId);
        return ServiceResult.Ok();
    }

    /// <summary>Cancels a planned restart, or dismisses one that did not happen. Also on an endpoint that is agent-only by now.</summary>
    public async Task<ServiceResult> CancelAsync(Caller caller, Guid restartId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsRestart))
        {
            return ServiceResult.Forbidden();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.Create(caller.Scope);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var restart = await db.EndpointRestarts.AsNoTracking().SingleOrDefaultAsync(r => r.Id == restartId, cancellationToken);
        if (restart is null)
        {
            return ServiceResult.NotFound("planned restart");
        }

        // On the state that was read: the workers may start it at this very moment, and then it is not cancelled.
        var read = restart.State;
        var cancelled = read is EndpointRestartState.Planned or EndpointRestartState.Failed
            ? await db.EndpointRestarts.Where(r => r.Id == restartId && r.State == read)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, EndpointRestartState.Cancelled).SetProperty(r => r.ClosedAt, now), cancellationToken)
            : 0;
        if (cancelled == 0)
        {
            return ServiceResult.Fail(restart.ClosedAt is not null
                ? "This restart was already cancelled or carried out."
                : "This restart has started and can no longer be cancelled here. Its job is on the Jobs tab.");
        }

        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EndpointRestartCancelled, "Endpoint", restart.EndpointId.ToString(), restart.ClientId,
            new { RestartId = restart.Id, restart.DueAt, PlannedBy = restart.RequestedByName, Dismissed = read == EndpointRestartState.Failed }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await PublishAsync(NotificationChannels.EndpointStatus, restart.EndpointId);
        return ServiceResult.Ok();
    }

    private sealed record RestartEndpoint(Guid Id, Guid ClientId, string Hostname, EndpointTier Tier, EndpointSource Source, bool IsOnline,
        string OsPlatform, string OsName, string AgentVersion, string LoggedOnUser);

    private static Task<RestartEndpoint?> LoadAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken) =>
        db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId)
            .Select(e => new RestartEndpoint(e.Id, e.ClientId, e.Hostname, e.Tier, e.Source, e.IsOnline, e.OsPlatform, e.OsName, e.AgentVersion,
                e.Inventory != null ? e.Inventory.LoggedOnUser : string.Empty))
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>One restart request per endpoint at a time, until the transaction ends.</summary>
    private static Task<int> LockAsync(FleetoDbContext db, Guid endpointId, CancellationToken cancellationToken)
    {
        var key = "endpoint-restart:" + endpointId.ToString("N");
        return db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
    }

    private async Task<string?> ProblemAsync(FleetoDbContext db, RestartEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (endpoint.Source != EndpointSource.Agent)
        {
            return "This endpoint has no Fleeto agent.";
        }

        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        return TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed
            ? "Fleeto restarts managed endpoints only. Switch the endpoint to managed first."
            : RestartRules.Problem(endpoint.OsPlatform, endpoint.AgentVersion);
    }

    private static string? OfflineProblem(RestartEndpoint endpoint) =>
        endpoint.IsOnline ? null : "This endpoint is offline, so it cannot be restarted now. Try again when it is online, or choose Restart later.";

    private static string Name(Caller caller) => caller.Name.Length <= 200 ? caller.Name : caller.Name[..200];

    private async Task PublishAsync(string channel, Guid endpointId)
    {
        try
        {
            await _bus.PublishAsync(channel, endpointId.ToString(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Already stored: a lost notification only delays open pages.
            _logger.LogWarning(ex, "Could not publish the restart of endpoint {EndpointId}", endpointId);
        }
    }
}
