using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>An endpoint that enrolled with a deployment token and waits for approval, with what a person needs to decide.</summary>
public sealed record PendingEndpointRow(Guid Id, string Hostname, Guid ClientId, string ClientCode, string ClientName, Guid SiteId, string SiteName,
    string SerialNumber, string Manufacturer, string Model, string OsName, string LoggedOnUser, string? PublicIpAddress, string? TokenName,
    DateTime EnrolledAt, bool IsOnline, IReadOnlyList<SiteOption> ClientSites);

/// <summary>
/// The approval of endpoints that enrolled with a deployment token (0.9.0): the list of those waiting, approving (optionally moving them
/// to another site of the same client and switching them to managed in the same step) and rejecting. Needs "Approve endpoints" and the
/// whole site of every endpoint, as creating the token needed the whole site.
/// </summary>
public sealed class PendingEndpointService
{
    /// <summary>At most this many waiting endpoints are listed at once; the rest show after these are handled.</summary>
    public const int ListLimit = 500;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly EndpointApprovalService _approvals;
    private readonly EndpointService _endpoints;
    private readonly EnrollmentService _enrollment;

    public PendingEndpointService(IFleetoDbContextFactory dbFactory, EndpointApprovalService approvals, EndpointService endpoints,
        EnrollmentService enrollment)
    {
        _dbFactory = dbFactory;
        _approvals = approvals;
        _endpoints = endpoints;
        _enrollment = enrollment;
    }

    /// <summary>How many endpoints the caller could approve wait now, in the client or site when given; 0 without the permission.</summary>
    public async Task<int> CountAsync(Caller caller, Guid? clientId = null, Guid? siteId = null, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsApprove))
        {
            return 0;
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var sites = await Filter(db.Endpoints.AsNoTracking().Where(e => e.ApprovalState == EndpointApprovalState.Pending), clientId, siteId)
            .GroupBy(e => new { e.ClientId, e.SiteId })
            .Select(g => new { g.Key.ClientId, g.Key.SiteId, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return sites.Where(s => caller.HasWholeSite(s.ClientId, s.SiteId)).Sum(s => s.Count);
    }

    public async Task<IReadOnlyList<PendingEndpointRow>> ListAsync(Caller caller, Guid? clientId = null, Guid? siteId = null,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.EndpointsApprove);
        await using var db = _dbFactory.Create(caller.Scope);
        var rows = await Filter(db.Endpoints.AsNoTracking().Where(e => e.ApprovalState == EndpointApprovalState.Pending), clientId, siteId)
            .OrderBy(e => e.EnrolledAt).ThenBy(e => e.Id)
            .Take(ListLimit)
            .Select(e => new
            {
                e.Id,
                e.Hostname,
                e.ClientId,
                ClientCode = db.Clients.Where(c => c.Id == e.ClientId).Select(c => c.Code).FirstOrDefault() ?? string.Empty,
                ClientName = db.Clients.Where(c => c.Id == e.ClientId).Select(c => c.Name).FirstOrDefault() ?? string.Empty,
                e.SiteId,
                SiteName = e.Site!.Name,
                SerialNumber = e.Inventory != null ? e.Inventory.SerialNumber : string.Empty,
                Manufacturer = e.Inventory != null ? e.Inventory.Manufacturer : string.Empty,
                Model = e.Inventory != null ? e.Inventory.Model : string.Empty,
                e.OsName,
                LoggedOnUser = e.Inventory != null ? e.Inventory.LoggedOnUser : string.Empty,
                e.PublicIpAddress,
                TokenName = db.EnrollmentTokens.Where(t => t.Id == e.EnrolledWithTokenId).Select(t => t.Name).FirstOrDefault(),
                e.EnrolledAt,
                e.IsOnline
            })
            .ToListAsync(cancellationToken);

        var visible = rows.Where(r => caller.HasWholeSite(r.ClientId, r.SiteId)).ToList();
        var clientIds = visible.Select(r => r.ClientId).Distinct().ToList();
        var sites = (await db.Sites.AsNoTracking().Where(s => clientIds.Contains(s.ClientId)).OrderBy(s => s.Name)
                .Select(s => new { s.Id, s.ClientId, s.Name }).ToListAsync(cancellationToken))
            .Where(s => caller.HasWholeSite(s.ClientId, s.Id))
            .GroupBy(s => s.ClientId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<SiteOption>)g.Select(s => new SiteOption(s.Id, s.Name)).ToList());
        return visible.Select(r => new PendingEndpointRow(r.Id, r.Hostname, r.ClientId, r.ClientCode, r.ClientName, r.SiteId, r.SiteName,
            r.SerialNumber, r.Manufacturer, r.Model, r.OsName, r.LoggedOnUser, r.PublicIpAddress, r.TokenName, r.EnrolledAt, r.IsOnline,
            sites.GetValueOrDefault(r.ClientId) ?? [])).ToList();
    }

    /// <summary>
    /// Approves the endpoints, all or none. With <paramref name="targetSiteId"/> they move to that site of their client afterwards
    /// (needs "Move endpoints"), and with <paramref name="makeManaged"/> they switch to managed (needs "Switch the license tier" and a
    /// free license). A move or switch that fails leaves them approved and says why.
    /// </summary>
    public async Task<ServiceResult<int>> ApproveAsync(Caller caller, IReadOnlyCollection<Guid> endpointIds, Guid? targetSiteId, bool makeManaged,
        CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsApprove) ||
            (targetSiteId is not null && !caller.Has(Permissions.EndpointsMove)) ||
            (makeManaged && !caller.Has(Permissions.EndpointsTier)))
        {
            return ServiceResult<int>.Forbidden();
        }

        var ids = endpointIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return ServiceResult<int>.Fail("Select at least one endpoint.");
        }

        await using (var db = _dbFactory.Create(caller.Scope))
        {
            var targets = await db.Endpoints.AsNoTracking().Where(e => ids.Contains(e.Id))
                .Select(e => new { e.Id, e.ClientId, e.SiteId }).ToListAsync(cancellationToken);
            if (targets.Count != ids.Count)
            {
                return ServiceResult<int>.NotFound("endpoint");
            }

            if (targets.Any(t => !caller.HasWholeSite(t.ClientId, t.SiteId)))
            {
                return ServiceResult<int>.Fail(ServiceResult.WholeSiteProblem);
            }

            if (targetSiteId is { } siteId)
            {
                var site = await db.Sites.AsNoTracking().Where(s => s.Id == siteId).Select(s => new { s.Id, s.ClientId }).SingleOrDefaultAsync(cancellationToken);
                if (site is null)
                {
                    return ServiceResult<int>.NotFound("site");
                }

                if (targets.Any(t => t.ClientId != site.ClientId))
                {
                    return ServiceResult<int>.Fail("An endpoint can only move to a site of its own client. Approve endpoints of other clients separately.");
                }

                if (!caller.HasWholeSite(site.ClientId, site.Id))
                {
                    return ServiceResult<int>.Fail(ServiceResult.WholeSiteProblem);
                }
            }
        }

        var approved = await _approvals.ApproveAsync(ids, caller.ToActor(), cancellationToken);
        if (!approved.Success)
        {
            return ServiceResult<int>.Fail(approved.Problem!);
        }

        var problems = new List<string>();
        if (targetSiteId is { } target)
        {
            foreach (var id in ids)
            {
                var moved = await _endpoints.MoveAsync(caller, id, target, cancellationToken);
                if (!moved.Success)
                {
                    problems.Add(moved.Problem!);
                    break;
                }
            }
        }

        if (makeManaged && problems.Count == 0)
        {
            var switched = await _endpoints.SetTierAsync(caller, ids, EndpointTier.Managed, cancellationToken: cancellationToken);
            if (!switched.Success)
            {
                problems.Add(switched.Problem!);
            }
        }

        return problems.Count == 0
            ? ServiceResult<int>.Ok(approved.Changed)
            : ServiceResult<int>.Fail($"The endpoints were approved. {problems[0]}");
    }

    /// <summary>Rejects the endpoints: each one that still waits is deleted with its certificates. Returns how many were rejected.</summary>
    public async Task<ServiceResult<int>> RejectAsync(Caller caller, IReadOnlyCollection<Guid> endpointIds, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsApprove))
        {
            return ServiceResult<int>.Forbidden();
        }

        var ids = endpointIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return ServiceResult<int>.Fail("Select at least one endpoint.");
        }

        await using (var db = _dbFactory.Create(caller.Scope))
        {
            var targets = await db.Endpoints.AsNoTracking().Where(e => ids.Contains(e.Id))
                .Select(e => new { e.ClientId, e.SiteId }).ToListAsync(cancellationToken);
            if (targets.Any(t => !caller.HasWholeSite(t.ClientId, t.SiteId)))
            {
                return ServiceResult<int>.Fail(ServiceResult.WholeSiteProblem);
            }
        }

        await using var exclusions = await GroupExcludeGuard.EndpointsAsync(_dbFactory, caller, ids, cancellationToken);
        if (exclusions.Problem is { } groupProblem)
        {
            return ServiceResult<int>.Fail(groupProblem);
        }

        var rejected = await _approvals.RejectAsync(ids, caller.ToActor(), "Rejected by a user.", cancellationToken);
        return ServiceResult<int>.Ok(rejected);
    }

    /// <summary>
    /// Revokes a deployment token and rejects every endpoint from it that still waits, for a token that leaked. Needs "Add endpoints"
    /// to revoke and "Approve endpoints" to reject.
    /// </summary>
    public async Task<ServiceResult<int>> RevokeTokenAndRejectAsync(Caller caller, Guid tokenId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsEnroll) || !caller.Has(Permissions.EndpointsApprove))
        {
            return ServiceResult<int>.Forbidden();
        }

        var revoked = await _enrollment.RevokeAsync(caller, tokenId, cancellationToken);
        if (!revoked.Success)
        {
            return ServiceResult<int>.Fail(revoked.Problem!);
        }

        List<Guid> waiting;
        await using (var db = _dbFactory.Create(caller.Scope))
        {
            waiting = await db.Endpoints.AsNoTracking()
                .Where(e => e.EnrolledWithTokenId == tokenId && e.ApprovalState == EndpointApprovalState.Pending)
                .Select(e => e.Id).ToListAsync(cancellationToken);
        }

        if (waiting.Count == 0)
        {
            return ServiceResult<int>.Ok(0);
        }

        await using var exclusions = await GroupExcludeGuard.EndpointsAsync(_dbFactory, caller, waiting, cancellationToken);
        if (exclusions.Problem is { } groupProblem)
        {
            return ServiceResult<int>.Fail("The token was revoked, but its waiting endpoints were not rejected. " + groupProblem);
        }

        var rejected = await _approvals.RejectAsync(waiting, caller.ToActor(), "The deployment token was revoked and its waiting endpoints rejected.",
            cancellationToken);
        return ServiceResult<int>.Ok(rejected);
    }

    private static IQueryable<Core.Entities.Endpoint> Filter(IQueryable<Core.Entities.Endpoint> endpoints, Guid? clientId, Guid? siteId) =>
        siteId is { } site ? endpoints.Where(e => e.SiteId == site)
        : clientId is { } client ? endpoints.Where(e => e.ClientId == client)
        : endpoints;
}

/// <summary>The dashboard tile Waiting for approval (0.9.0): how many endpoints the user could approve wait now.</summary>
public sealed record PendingApprovalTile(int Count);

/// <summary>What the approve dialog returns: the site the endpoints belong in (null keeps theirs) and whether to switch them to managed.</summary>
public sealed record ApproveEndpointsChoice(Guid? SiteId, bool Managed);
