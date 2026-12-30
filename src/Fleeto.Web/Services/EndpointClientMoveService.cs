using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Web.Services;

/// <summary>A client an endpoint can move to, with its sites.</summary>
public sealed record MoveTargetClient(Guid Id, string Code, string Name, IReadOnlyList<SiteOption> Sites);

/// <summary>What the dialog Move to another client shows.</summary>
public sealed record MoveToClientOptions(Guid EndpointId, string Hostname, string ClientCode, string ClientName, int NoteCount,
    IReadOnlyList<MoveTargetClient> Clients);

/// <summary>What the dialog Move to another client asks for.</summary>
public sealed record MoveToClientChoice(Guid SiteId, bool KeepNotes);

/// <summary>
/// Moves an endpoint to another client without enrolling it again (0.9.0). The client is the tenant boundary, so this needs its own
/// permission and the whole of both clients, and the database does it in one function (<see cref="EndpointMoveSql"/>): the endpoint
/// keeps its id, certificates, tier and measurements; what was done for the old client is deleted. Refused while something runs on it.
/// </summary>
public sealed class EndpointClientMoveService
{
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger<EndpointClientMoveService> _logger;

    public EndpointClientMoveService(IFleetoDbContextFactory dbFactory, INotificationBus bus, TimeProvider time, ILogger<EndpointClientMoveService> logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _time = time;
        _logger = logger;
    }

    /// <summary>The other clients the caller has as a whole, with their sites.</summary>
    public async Task<ServiceResult<MoveToClientOptions>> GetOptionsAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsMoveClient))
        {
            return ServiceResult<MoveToClientOptions>.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId)
            .Join(db.Clients, e => e.ClientId, c => c.Id, (e, c) => new { e.Id, e.Hostname, e.ClientId, c.Code, c.Name })
            .Select(e => new { e.Hostname, e.ClientId, e.Code, e.Name, Notes = db.Notes.Count(n => n.EndpointId == e.Id) })
            .SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult<MoveToClientOptions>.NotFound("endpoint");
        }

        if (!caller.HasWholeClient(endpoint.ClientId))
        {
            return ServiceResult<MoveToClientOptions>.Fail(ServiceResult.WholeClientProblem);
        }

        var clients = (await db.Clients.AsNoTracking().Where(c => c.Id != endpoint.ClientId).OrderBy(c => c.Code)
                .Select(c => new { c.Id, c.Code, c.Name }).ToListAsync(cancellationToken))
            .Where(c => caller.HasWholeClient(c.Id)).ToList();
        var sites = (await db.Sites.AsNoTracking().Where(s => s.ClientId != endpoint.ClientId).OrderBy(s => s.Name)
            .Select(s => new { s.Id, s.ClientId, s.Name }).ToListAsync(cancellationToken)).ToLookup(s => s.ClientId);
        return ServiceResult<MoveToClientOptions>.Ok(new MoveToClientOptions(endpointId, endpoint.Hostname, endpoint.Code, endpoint.Name, endpoint.Notes,
            clients.Select(c => new MoveTargetClient(c.Id, c.Code, c.Name, sites[c.Id].Select(s => new SiteOption(s.Id, s.Name)).ToList()))
                .Where(c => c.Sites.Count > 0).ToList()));
    }

    public async Task<ServiceResult> MoveAsync(Caller caller, Guid endpointId, MoveToClientChoice choice, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsMoveClient))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId)
            .Join(db.Clients, e => e.ClientId, c => c.Id, (e, c) => new { e.Hostname, e.ClientId, e.SiteId, c.Code }).SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult.NotFound("endpoint");
        }

        var target = await db.Sites.AsNoTracking().Where(s => s.Id == choice.SiteId)
            .Select(s => new { s.Id, s.Name, s.ClientId, s.Client!.Code }).SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return ServiceResult.NotFound("site");
        }

        if (!caller.HasWholeClient(endpoint.ClientId) || !caller.HasWholeClient(target.ClientId))
        {
            return ServiceResult.Fail(ServiceResult.WholeClientProblem);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        List<Guid> affected;
        bool action1;
        try
        {
            // The rollups of a year can be a few hundred thousand rows.
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            // Before the endpoint itself, in the order of every other change to an effective policy.
            await EffectivePolicies.LockAsync(db, cancellationToken);
            await EndpointRevocationService.LockAsync(db, endpointId, cancellationToken);
            // Read before the move: it deletes the group rules that include this endpoint.
            affected = await AffectedAsync(db, endpointId, endpoint.ClientId, endpoint.SiteId, target.ClientId, target.Id, cancellationToken);
            var guarded = await ScriptApprovalGuard.BeforeAsync(db, caller, r => r.EndpointId == endpointId, cancellationToken);
            var scripts = await ScriptPlacementGuard.BeforeAsync(db, caller, endpointId, cancellationToken);
            action1 = await QueueAction1MoveAsync(db, caller, endpointId, endpoint.Hostname, endpoint.ClientId, target.ClientId, now, cancellationToken);

            var problem = await db.Database
                .SqlQuery<string?>($"""SELECT fleeto_move_endpoint({endpointId}, {target.Id}, {choice.KeepNotes}, {now}) AS "Value" """)
                .SingleAsync(cancellationToken);
            if (problem is not null)
            {
                return Refused(problem);
            }

            db.ConfigChangeEvents.Add(new ConfigChangeEvent { Scope = ConfigChangeScope.Endpoint, ScopeId = endpointId, CreatedAt = now });
            // An entry per client that names only that client: the people of one never read of the other. The two share their moment.
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EndpointMovedClient, "Endpoint", endpointId.ToString(), endpoint.ClientId,
                new { endpoint.Hostname, Change = "left", FromClientId = endpoint.ClientId, FromClient = endpoint.Code, FromSiteId = endpoint.SiteId, choice.KeepNotes }),
                now));
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EndpointMovedClient, "Endpoint", endpointId.ToString(), target.ClientId,
                new { endpoint.Hostname, Change = "arrived", ToClientId = target.ClientId, ToClient = target.Code, ToSiteId = target.Id, ToSite = target.Name, choice.KeepNotes }),
                now));

            await db.SaveChangesAsync(cancellationToken);
            if (await ScriptApprovalGuard.LosesApprovalAsync(db, guarded, cancellationToken))
            {
                return ServiceResult.Fail(ScriptApprovalGuard.Problem);
            }

            if (await ScriptPlacementGuard.AddsScriptAsync(db, scripts, endpointId, cancellationToken))
            {
                return ServiceResult.Fail(ScriptPlacementGuard.Problem);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when ((ex as PostgresException ?? ex.InnerException as PostgresException)?.SqlState is
                                   PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.ForeignKeyViolation)
        {
            // Something was written for the endpoint, or its site was deleted, at the same moment. Nothing moved.
            _logger.LogWarning(ex, "Endpoint {EndpointId} did not move to another client", endpointId);
            return ServiceResult.Fail("The endpoint or the site changed at the same moment, so nothing was moved. Try again.");
        }

        // The gateway reads the client of every certificate again and lets the agent and the watchdog reconnect under the new one. Without
        // the notification it finds out within a minute.
        await PublishAsync(NotificationChannels.Revocations, endpointId, cancellationToken);
        await PublishAsync(NotificationChannels.EndpointStatus, endpointId, cancellationToken);
        if (action1)
        {
            await IntegrationFollow.NotifyAsync(_bus, _logger, cancellationToken);
        }

        await AccessChanges.ApplyAsync(_dbFactory, _bus, _logger, affected, now, cancellationToken);
        return ServiceResult.Ok();
    }

    private static ServiceResult Refused(string problem) => problem switch
    {
        "endpoint" => ServiceResult.NotFound("endpoint"),
        "site" => ServiceResult.NotFound("site"),
        "same_client" => ServiceResult.Fail("The endpoint is in this client already. Change its site with Edit."),
        "pending" => ServiceResult.Fail("The endpoint waits for approval. Approve it first, then move it."),
        "job" => ServiceResult.Fail("A job is waiting or running on this endpoint. Wait until it ends or cancel it on the Jobs tab, then move the endpoint."),
        "deployment" => ServiceResult.Fail("An installation of updates is waiting or running on this endpoint. Move the endpoint when it ended."),
        "task" => ServiceResult.Fail("A task is waiting or running on this endpoint. Move the endpoint when the run ended."),
        "session" => ServiceResult.Fail("A remote session to this endpoint is open. Close it, then move the endpoint."),
        _ => ServiceResult.Fail("The endpoint was not moved. Try again.")
    };

    /// <summary>
    /// While Action1 follows the clients: the Action1 agent of the endpoint moves to the organization of the new client. Every such
    /// move needs an admin: an admin who moves the endpoint is the confirmation, unless another endpoint reports the same Action1 agent; a
    /// move by anybody else waits for one in Settings, Integrations. The workers judge it again (<c>Action1Claims</c>) before they ask
    /// Action1. True when one was queued.
    /// </summary>
    private static async Task<bool> QueueAction1MoveAsync(FleetoDbContext db, Caller caller, Guid endpointId, string hostname, Guid fromClientId, Guid toClientId,
        DateTime now, CancellationToken cancellationToken)
    {
        if (await IntegrationFollow.ActiveAsync(db, cancellationToken) is not { } integrationId)
        {
            return false;
        }

        var externalId = await db.EndpointPatchStates.AsNoTracking().Where(s => s.EndpointId == endpointId)
            .Select(s => s.ExternalEndpointId).SingleOrDefaultAsync(cancellationToken);
        var tenants = await db.IntegrationMappings.AsNoTracking()
            .Where(m => m.IntegrationId == integrationId && (m.ClientId == fromClientId || m.ClientId == toClientId))
            .ToDictionaryAsync(m => m.ClientId, m => m.ExternalTenantId, cancellationToken);
        if (string.IsNullOrEmpty(externalId) || !tenants.TryGetValue(fromClientId, out var from) || !tenants.ContainsKey(toClientId))
        {
            return false;
        }

        // A move that still waits named the client the endpoint is in now.
        await db.IntegrationOperations
            .Where(o => o.IntegrationId == integrationId && o.Kind == IntegrationOperationKind.MoveEndpoint && o.ExternalEndpointId == externalId)
            .ExecuteDeleteAsync(cancellationToken);
        var operation = IntegrationFollow.Operation(integrationId, IntegrationOperationKind.MoveEndpoint, toClientId, from, string.Empty, hostname, now);
        operation.ExternalEndpointId = externalId;
        var key = externalId.ToLowerInvariant();
        if (caller.IsAdmin && !await db.InventorySnapshots.AsNoTracking()
                .AnyAsync(i => i.EndpointId != endpointId && i.Action1AgentId.ToLower() == key, cancellationToken))
        {
            operation.ClaimedByEndpointId = endpointId;
            operation.ConfirmedAt = now;
            operation.ConfirmedByUserId = caller.UserId;
            operation.ConfirmedByName = SafeText.Cut(caller.Name, 200);
        }

        db.IntegrationOperations.Add(operation);
        return true;
    }

    /// <summary>Members of a group with a rule on either client or site or on the endpoint: what they reach can change.</summary>
    private static async Task<List<Guid>> AffectedAsync(FleetoDbContext db, Guid endpointId, Guid fromClientId, Guid fromSiteId, Guid toClientId,
        Guid toSiteId, CancellationToken cancellationToken) =>
        await db.UserGroupRules.AsNoTracking()
            .Where(r => r.EndpointId == endpointId || r.SiteId == fromSiteId || r.SiteId == toSiteId || r.ClientId == fromClientId || r.ClientId == toClientId)
            .Join(db.UserGroupMembers, r => r.GroupId, m => m.GroupId, (_, m) => m.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

    private async Task PublishAsync(string channel, Guid endpointId, CancellationToken cancellationToken)
    {
        try
        {
            await _bus.PublishAsync(channel, endpointId.ToString(), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not publish the move of endpoint {EndpointId} on {Channel}", endpointId, channel);
        }
    }
}
