using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Services;

public sealed record ApprovalResult(bool Success, string? Problem, int Changed)
{
    public static ApprovalResult Fail(string problem) => new(false, problem, 0);
}

/// <summary>
/// Approves and rejects endpoints that enrolled with a deployment token and wait for approval (0.9.0). Approving marks the endpoint
/// approved; it stays agent-only until a user switches it to managed (web does that in the same step when asked). Rejecting deletes the
/// endpoint with its certificates, so the agent can never connect again, and keeps its host name, serial number and model in the audit
/// log. Both only act on endpoints that still wait: an endpoint approved or deleted in the meantime is left alone.
/// </summary>
public sealed class EndpointApprovalService
{
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;

    public EndpointApprovalService(IFleetoDbContextFactory dbFactory, INotificationBus bus, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _time = time;
    }

    /// <summary>Approves the endpoints, all or none. Scoped to the actor, so endpoints outside its clients are not found.</summary>
    public async Task<ApprovalResult> ApproveAsync(IReadOnlyCollection<Guid> endpointIds, Actor actor, CancellationToken cancellationToken = default)
    {
        if (endpointIds.Count == 0)
        {
            return new ApprovalResult(true, null, 0);
        }

        await using var db = _dbFactory.Create(actor.Scope);
        var strategy = db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var ids = endpointIds.Distinct().OrderBy(id => id).ToList();
            foreach (var id in ids)
            {
                // The lock fleeto-signer takes to issue a certificate, so a rejection or approval in flight is seen.
                await EndpointRevocationService.LockAsync(db, id, cancellationToken);
            }

            var endpoints = await db.Endpoints.Where(e => ids.Contains(e.Id)).ToListAsync(cancellationToken);
            if (endpoints.Count != ids.Count)
            {
                return ApprovalResult.Fail("One or more endpoints no longer exist. Refresh the page and try again.");
            }

            if (endpoints.Any(e => e.ApprovalState != EndpointApprovalState.Pending))
            {
                return ApprovalResult.Fail("One or more endpoints no longer wait for approval. Refresh the page and try again.");
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var serials = await SerialsAsync(db, ids, cancellationToken);
            foreach (var endpoint in endpoints)
            {
                endpoint.ApprovalState = EndpointApprovalState.Approved;
                endpoint.ApprovedAt = now;
                endpoint.ApprovedByUserId = actor.UserId;
                endpoint.ApprovedByName = actor.Name.Length > 200 ? actor.Name[..200] : actor.Name;
                endpoint.UpdatedAt = now;
                db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.EndpointApproved, "Endpoint", endpoint.Id.ToString(),
                    endpoint.ClientId, AuditActorType.User, actor.UserId.ToString(), actor.Name,
                    new
                    {
                        endpoint.Hostname,
                        SerialNumber = serials.GetValueOrDefault(endpoint.Id),
                        endpoint.SiteId,
                        TokenId = endpoint.EnrolledWithTokenId
                    }, actor.IpAddress), now));
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new ApprovalResult(true, null, endpoints.Count);
        });

        if (result.Success)
        {
            foreach (var id in endpointIds)
            {
                await _bus.PublishAsync(NotificationChannels.EndpointStatus, id.ToString(), cancellationToken);
            }
        }

        return result;
    }

    /// <summary>
    /// Rejects the endpoints that still wait for approval: each is deleted with its certificates. Returns how many were rejected;
    /// endpoints that were approved or deleted in the meantime are skipped.
    /// </summary>
    public async Task<int> RejectAsync(IReadOnlyCollection<Guid> endpointIds, Actor actor, string reason, CancellationToken cancellationToken = default)
    {
        await using var db = _dbFactory.Create(actor.Scope);
        return await RejectAsync(db, endpointIds, AuditActorType.User, actor.UserId.ToString(), actor.Name, actor.IpAddress, reason, cancellationToken);
    }

    /// <summary>The workers' rejection of endpoints that waited longer than <see cref="EndpointApprovalRules.AutoRejectAfter"/>.</summary>
    public async Task<int> RejectExpiredAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - EndpointApprovalRules.AutoRejectAfter;
        await using var db = _dbFactory.CreateSystem();
        var expired = await db.Endpoints.AsNoTracking()
            .Where(e => e.ApprovalState == EndpointApprovalState.Pending && e.EnrolledAt < cutoff)
            .OrderBy(e => e.EnrolledAt)
            .Select(e => e.Id)
            .Take(500)
            .ToListAsync(cancellationToken);
        if (expired.Count == 0)
        {
            return 0;
        }

        return await RejectAsync(db, expired, AuditActorType.System, "system", "System", null,
            $"Nobody approved the endpoint within {EndpointApprovalRules.AutoRejectAfter.TotalDays:0} days.", cancellationToken);
    }

    private async Task<int> RejectAsync(FleetoDbContext db, IReadOnlyCollection<Guid> endpointIds, AuditActorType actorType, string actorId,
        string actorName, string? ipAddress, string reason, CancellationToken cancellationToken)
    {
        var rejected = new List<Guid>();
        foreach (var id in endpointIds.Distinct())
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await EndpointRevocationService.LockAsync(db, id, cancellationToken);
            var endpoint = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
            if (endpoint is null || endpoint.ApprovalState != EndpointApprovalState.Pending)
            {
                await transaction.RollbackAsync(cancellationToken);
                continue;
            }

            var inventory = await db.InventorySnapshots.AsNoTracking().Where(i => i.EndpointId == id)
                .Select(i => new { i.SerialNumber, i.Manufacturer, i.Model }).SingleOrDefaultAsync(cancellationToken);
            var now = _time.GetUtcNow().UtcDateTime;
            db.Endpoints.Remove(endpoint);
            db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.EndpointRejected, "Endpoint", id.ToString(), endpoint.ClientId,
                actorType, actorId, actorName,
                new
                {
                    endpoint.Hostname,
                    inventory?.SerialNumber,
                    inventory?.Manufacturer,
                    inventory?.Model,
                    endpoint.SiteId,
                    TokenId = endpoint.EnrolledWithTokenId,
                    endpoint.PublicIpAddress,
                    Reason = reason.Length > 500 ? reason[..500] : reason
                }, ipAddress), now));
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            rejected.Add(id);
        }

        foreach (var id in rejected)
        {
            await _bus.PublishAsync(NotificationChannels.Revocations, id.ToString(), cancellationToken);
            await _bus.PublishAsync(NotificationChannels.EndpointStatus, id.ToString(), cancellationToken);
        }

        return rejected.Count;
    }

    private static async Task<Dictionary<Guid, string>> SerialsAsync(FleetoDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await db.InventorySnapshots.AsNoTracking().Where(i => ids.Contains(i.EndpointId))
            .ToDictionaryAsync(i => i.EndpointId, i => i.SerialNumber, cancellationToken);
}
