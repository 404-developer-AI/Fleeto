using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

public sealed record ClientListItem(Guid Id, string Code, string Name, string? TemplateName, int SiteCount, int EndpointCount,
    int OnlineCount, int OpenAlertCount);

public sealed record SiteListItem(Guid Id, string Name, string? Description, bool FromTemplate, int EndpointCount, int OnlineCount,
    int OpenAlertCount, string? PolicyName);

public sealed record ClientDetail(Guid Id, string Code, string Name, Guid? ClientTemplateId, string? TemplateName, DateTime CreatedAt,
    IReadOnlyList<SiteListItem> Sites, MaintenancePeriod Maintenance, IReadOnlyList<TagView> Tags);

public sealed record ClientOption(Guid Id, string Code, string Name);

/// <summary>
/// A client in the clients panel, with its sites and live counts. <see cref="InMaintenanceCount"/> counts endpoints in effective
/// maintenance, and endpoints whose only unresolved alerts are on hold (decided 2026-10-18: they show like maintenance);
/// <see cref="MaintenanceActive"/> is the client's own maintenance. <see cref="OpenAlertCount"/> and <see cref="WorstAlert"/>
/// count only the open alerts of its endpoints that are not in maintenance: the panel shows what needs attention, and maintenance has its
/// own badge. <see cref="WorstAlert"/> is null when there is no such alert; it colors the icon and the alert badge in the panel.
/// </summary>
public sealed record ClientTreeItem(Guid Id, string Code, string Name, int EndpointCount, int OnlineCount, int OpenAlertCount,
    IReadOnlyList<SiteTreeItem> Sites, bool MaintenanceActive = false, int InMaintenanceCount = 0)
{
    public IReadOnlyList<TagView> Tags { get; init; } = [];

    public AlertSeverity? WorstAlert { get; init; }
}

/// <summary>A site in the clients panel; <see cref="WorstAlert"/> as on <see cref="ClientTreeItem"/>.</summary>
public sealed record SiteTreeItem(Guid Id, string Name, int EndpointCount, int OnlineCount, int OpenAlertCount, bool MaintenanceActive = false,
    int InMaintenanceCount = 0)
{
    public AlertSeverity? WorstAlert { get; init; }
}

/// <summary>Clients: list, create (optionally from a client template), rename, detach from template, delete.</summary>
public sealed class ClientService
{
    /// <summary>Name of the site created for a client without a client template: a client has at least one site.</summary>
    public const string DefaultSiteName = "Main site";

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger<ClientService> _logger;

    public ClientService(IFleetoDbContextFactory dbFactory, INotificationBus bus, TimeProvider time, ILogger<ClientService> logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _time = time;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ClientListItem>> ListAsync(Caller caller, string? search = null, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var now = _time.GetUtcNow().UtcDateTime; // alerts on hold are not counted as open
        var query = db.Clients.AsNoTracking();
        var mayViewAlerts = caller.Has(Permissions.AlertsView);
        if (ServiceSupport.Clean(search) is { } term)
        {
            var pattern = ServiceSupport.LikePattern(term);
            query = query.Where(c => EF.Functions.ILike(c.Code, pattern, ServiceSupport.LikeEscape) ||
                                     EF.Functions.ILike(c.Name, pattern, ServiceSupport.LikeEscape));
        }

        return await query
            .OrderBy(c => c.Code)
            .Take(1000)
            .Select(c => new ClientListItem(
                c.Id,
                c.Code,
                c.Name,
                db.ClientTemplates.Where(t => t.Id == c.ClientTemplateId).Select(t => t.Name).FirstOrDefault(),
                db.Sites.Count(s => s.ClientId == c.Id),
                db.Endpoints.Count(e => e.ClientId == c.Id),
                db.Endpoints.Count(e => e.ClientId == c.Id && e.IsOnline),
                mayViewAlerts ? db.Alerts.Count(a => a.ClientId == c.Id && a.State != AlertState.Resolved && (a.HeldUntil == null || a.HeldUntil <= now)) : 0))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Clients with their sites and tags for the clients panel. A search on code, name or tag keeps the matching clients; a search
    /// that matches a site name keeps that site's client too. With <paramref name="tagIds"/>, only clients that carry every one of
    /// those tags are kept.
    /// </summary>
    public async Task<IReadOnlyList<ClientTreeItem>> ListTreeAsync(Caller caller, string? search = null, IReadOnlyCollection<Guid>? tagIds = null,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var now = _time.GetUtcNow().UtcDateTime; // alerts on hold are not counted as open
        var clients = db.Clients.AsNoTracking();
        if (ServiceSupport.Clean(search) is { } term)
        {
            var pattern = ServiceSupport.LikePattern(term);
            clients = clients.Where(c => EF.Functions.ILike(c.Code, pattern, ServiceSupport.LikeEscape) ||
                                         EF.Functions.ILike(c.Name, pattern, ServiceSupport.LikeEscape) ||
                                         db.Sites.Any(s => s.ClientId == c.Id && EF.Functions.ILike(s.Name, pattern, ServiceSupport.LikeEscape)) ||
                                         db.ClientTags.Any(l => l.ClientId == c.Id && EF.Functions.ILike(l.Tag!.Name, pattern, ServiceSupport.LikeEscape)));
        }

        if (tagIds is { Count: > 0 })
        {
            var wanted = tagIds.Distinct().ToArray();
            clients = clients.Where(c => db.ClientTags.Count(l => l.ClientId == c.Id && wanted.Contains(l.TagId)) == wanted.Length);
        }

        var clientRows = await clients
            .OrderBy(c => c.Code)
            .Take(1000)
            .Select(c => new
            {
                c.Id,
                c.Code,
                c.Name,
                Endpoints = db.Endpoints.Count(e => e.ClientId == c.Id),
                Online = db.Endpoints.Count(e => e.ClientId == c.Id && e.IsOnline),
                Maintenance = c.MaintenanceStartedAt != null && c.MaintenanceStartedAt <= now && (c.MaintenanceEndsAt == null || c.MaintenanceEndsAt > now)
            })
            .ToListAsync(cancellationToken);

        var clientIds = clientRows.Select(c => c.Id).ToList();
        var siteRows = await db.Sites.AsNoTracking()
            .Where(s => clientIds.Contains(s.ClientId))
            .OrderBy(s => s.Name)
            .Select(s => new
            {
                s.ClientId,
                Item = new SiteTreeItem(
                    s.Id,
                    s.Name,
                    db.Endpoints.Count(e => e.SiteId == s.Id),
                    db.Endpoints.Count(e => e.SiteId == s.Id && e.IsOnline),
                    0,
                    s.MaintenanceStartedAt != null && s.MaintenanceStartedAt <= now && (s.MaintenanceEndsAt == null || s.MaintenanceEndsAt > now))
            })
            .ToListAsync(cancellationToken);

        // One grouped count for the whole tree instead of a subquery per client and site.
        var inMaintenance = await db.Endpoints.AsNoTracking()
            .Where(e => clientIds.Contains(e.ClientId))
            .Where(MaintenanceRules.EndpointInMaintenance(now, db.MaintenanceWindowOccurrences, EffectivePolicies.Query(db)))
            .GroupBy(e => new { e.ClientId, e.SiteId })
            .Select(g => new { g.Key.ClientId, g.Key.SiteId, Count = g.Count() })
            .ToListAsync(cancellationToken);

        // Endpoints outside maintenance whose unresolved alerts are all on hold count with them: on hold shows as maintenance. Without
        // View alerts nothing of the alerts is counted.
        var mayViewAlerts = caller.Has(Permissions.AlertsView);
        var onHold = await db.Endpoints.AsNoTracking()
            .Where(e => mayViewAlerts && clientIds.Contains(e.ClientId))
            .Where(e => db.Alerts.Any(a => a.EndpointId == e.Id && a.State != AlertState.Resolved && a.HeldUntil != null && a.HeldUntil > now) &&
                        !db.Alerts.Any(a => a.EndpointId == e.Id && a.State != AlertState.Resolved && (a.HeldUntil == null || a.HeldUntil <= now)))
            .Where(MaintenanceRules.EndpointNotInMaintenance(now, db.MaintenanceWindowOccurrences, EffectivePolicies.Query(db)))
            .GroupBy(e => new { e.ClientId, e.SiteId })
            .Select(g => new { g.Key.ClientId, g.Key.SiteId, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var maintenanceLike = inMaintenance.Concat(onHold).ToList();
        var siteMaintenance = maintenanceLike.GroupBy(m => m.SiteId).ToDictionary(g => g.Key, g => g.Sum(m => m.Count));
        var clientMaintenance = maintenanceLike.GroupBy(m => m.ClientId).ToDictionary(g => g.Key, g => g.Sum(m => m.Count));

        // The open alerts per site and severity, of endpoints that are not in maintenance: an endpoint in maintenance never counts
        // for or colors its site or client, whatever its alerts.
        var openAlerts = await db.Alerts.AsNoTracking()
            .Where(a => mayViewAlerts && clientIds.Contains(a.ClientId) && a.State != AlertState.Resolved && (a.HeldUntil == null || a.HeldUntil <= now))
            .Join(db.Endpoints.Where(MaintenanceRules.EndpointNotInMaintenance(now, db.MaintenanceWindowOccurrences, EffectivePolicies.Query(db))),
                a => a.EndpointId, e => e.Id, (a, e) => new { e.ClientId, e.SiteId, a.Severity })
            .GroupBy(a => new { a.ClientId, a.SiteId, a.Severity })
            .Select(g => new { g.Key.ClientId, g.Key.SiteId, g.Key.Severity, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var siteAlerts = openAlerts.GroupBy(a => a.SiteId)
            .ToDictionary(g => g.Key, g => (Count: g.Sum(a => a.Count), Worst: g.Max(a => a.Severity)));
        var clientAlerts = openAlerts.GroupBy(a => a.ClientId)
            .ToDictionary(g => g.Key, g => (Count: g.Sum(a => a.Count), Worst: g.Max(a => a.Severity)));

        var sitesByClient = siteRows.GroupBy(s => s.ClientId).ToDictionary(g => g.Key,
            g => (IReadOnlyList<SiteTreeItem>)g.Select(s => s.Item with
            {
                OpenAlertCount = siteAlerts.TryGetValue(s.Item.Id, out var alerts) ? alerts.Count : 0,
                InMaintenanceCount = siteMaintenance.GetValueOrDefault(s.Item.Id),
                WorstAlert = siteAlerts.TryGetValue(s.Item.Id, out var worst) ? worst.Worst : null
            }).ToList());
        var tags = await TagService.ForClientsAsync(db, clientIds, cancellationToken);
        return clientRows
            .Select(c => new ClientTreeItem(c.Id, c.Code, c.Name, c.Endpoints, c.Online,
                clientAlerts.TryGetValue(c.Id, out var alerts) ? alerts.Count : 0, sitesByClient.GetValueOrDefault(c.Id, []),
                c.Maintenance, clientMaintenance.GetValueOrDefault(c.Id))
            {
                Tags = tags.GetValueOrDefault(c.Id, []),
                WorstAlert = clientAlerts.TryGetValue(c.Id, out var worst) ? worst.Worst : null
            })
            .ToList();
    }

    /// <summary>
    /// Code and name of the clients the caller's groups give, to filter on or limit something to. Every user with a role may read
    /// them (0.6.0): pages such as the scripts, the policies and the audit log need them without the Clients workspace.
    /// </summary>
    public async Task<IReadOnlyList<ClientOption>> ListOptionsAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        await using var db = _dbFactory.Create(caller.Scope);
        return await db.Clients.AsNoTracking().OrderBy(c => c.Code)
            .Select(c => new ClientOption(c.Id, c.Code, c.Name))
            .ToListAsync(cancellationToken);
    }

    public async Task<ClientDetail?> GetAsync(Caller caller, Guid clientId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var now = _time.GetUtcNow().UtcDateTime; // alerts on hold are not counted as open
        var client = await db.Clients.AsNoTracking()
            .Where(c => c.Id == clientId)
            .Select(c => new
            {
                c.Id,
                c.Code,
                c.Name,
                c.ClientTemplateId,
                TemplateName = db.ClientTemplates.Where(t => t.Id == c.ClientTemplateId).Select(t => t.Name).FirstOrDefault(),
                c.CreatedAt,
                Maintenance = new MaintenancePeriod(c.MaintenanceStartedAt, c.MaintenanceEndsAt, c.MaintenanceStartedByName, c.MaintenanceReason)
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (client is null)
        {
            return null;
        }

        var mayViewAlerts = caller.Has(Permissions.AlertsView);
        var sites = await db.Sites.AsNoTracking()
            .Where(s => s.ClientId == clientId)
            .OrderBy(s => s.Name)
            .Select(s => new SiteListItem(
                s.Id,
                s.Name,
                s.Description,
                s.ClientTemplateSiteId != null,
                db.Endpoints.Count(e => e.SiteId == s.Id),
                db.Endpoints.Count(e => e.SiteId == s.Id && e.IsOnline),
                mayViewAlerts ? db.Alerts.Count(a => a.State != AlertState.Resolved && (a.HeldUntil == null || a.HeldUntil <= now) && db.Endpoints.Any(e => e.Id == a.EndpointId && e.SiteId == s.Id)) : 0,
                null))
            .ToListAsync(cancellationToken);

        // The policy each site passes on: its own, else the client's, else the default policy; per class when they differ.
        var policyNames = await LinkService.SitePolicyNamesAsync(db, clientId, cancellationToken);
        sites = sites.Select(s => s with { PolicyName = policyNames.GetValueOrDefault(s.Id) }).ToList();

        var tags = await TagService.ForClientsAsync(db, [client.Id], cancellationToken);
        return new ClientDetail(client.Id, client.Code, client.Name, client.ClientTemplateId, client.TemplateName, client.CreatedAt, sites,
            client.Maintenance, tags.GetValueOrDefault(client.Id, []));
    }

    /// <summary>
    /// Creates a client. With a client template, the template's sites and their links are created in the same unit of
    /// work (<see cref="ClientTemplateSync"/>); without one, a single site named <see cref="DefaultSiteName"/> is created.
    /// The <paramref name="tags"/> are given to the client in the same transaction, a new one created with the color of
    /// its name as in <see cref="TagService.SetClientTagsAsync"/>.
    /// </summary>
    public async Task<ServiceResult<Guid>> CreateAsync(Caller caller, string? code, string? name, Guid? clientTemplateId,
        IEnumerable<string?>? tags = null, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ClientsCreate))
        {
            return ServiceResult<Guid>.Forbidden();
        }

        // A user whose groups do not grow with new clients would not see the client it made (0.6.0).
        if (!caller.Scope.IncludesNewClients)
        {
            return ServiceResult<Guid>.Fail(ServiceResult.NewClientProblem);
        }

        var normalizedCode = ClientCode.Normalize(code);
        if (ClientCode.Validate(normalizedCode) is { } codeProblem)
        {
            return ServiceResult<Guid>.Fail(codeProblem);
        }

        var cleanName = ServiceSupport.Clean(name);
        if (cleanName is null || cleanName.Length > 200)
        {
            return ServiceResult<Guid>.Fail("Enter a client name of at most 200 characters.");
        }

        var (tagNames, tagProblem) = TagService.CleanNames(tags ?? []);
        if (tagProblem is not null)
        {
            return ServiceResult<Guid>.Fail(tagProblem);
        }

        // Two technicians can create the same new tag at the same moment: the second one finds it on the next attempt.
        // A code taken meanwhile is found by the check at the start of that attempt.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CreateOnceAsync(caller, normalizedCode, cleanName, clientTemplateId, tagNames, cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                if (attempt >= 3)
                {
                    return ServiceResult<Guid>.Fail($"A client with code {normalizedCode} already exists. Choose another code.");
                }
            }
        }
    }

    private async Task<ServiceResult<Guid>> CreateOnceAsync(Caller caller, string normalizedCode, string cleanName, Guid? clientTemplateId,
        List<string> tagNames, CancellationToken cancellationToken)
    {
        var clientId = Guid.NewGuid();
        // A group for all clients gives the new client as a whole, from the moment it exists (0.6.0).
        await using var db = _dbFactory.Create(caller.Scope is AccessScope scope ? scope.WithNewClient(clientId) : caller.Scope);
        if (await db.Clients.IgnoreQueryFilters().AnyAsync(c => c.Code == normalizedCode, cancellationToken))
        {
            return ServiceResult<Guid>.Fail($"A client with code {normalizedCode} already exists. Choose another code.");
        }

        string? templateName = null;
        if (clientTemplateId is { } templateId)
        {
            templateName = await db.ClientTemplates.Where(t => t.Id == templateId).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken);
            if (templateName is null)
            {
                return ServiceResult<Guid>.NotFound("client template");
            }
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var client = new Client
        {
            Id = clientId,
            Code = normalizedCode,
            Name = cleanName,
            ClientTemplateId = clientTemplateId,
            CreatedAt = now,
            UpdatedAt = now
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Clients.Add(client);
        await db.SaveChangesAsync(cancellationToken);

        if (clientTemplateId is not null)
        {
            // As following the template does: its script checks and tasks run on the endpoints of the new client.
            var monitoringTemplates = await db.ClientTemplates.Where(t => t.Id == clientTemplateId)
                .SelectMany(t => t.MonitoringTemplates.Select(m => m.MonitoringTemplateId))
                .Union(db.ClientTemplates.Where(t => t.Id == clientTemplateId)
                    .SelectMany(t => t.Sites).SelectMany(s => s.MonitoringTemplates.Select(m => m.MonitoringTemplateId)))
                .ToListAsync(cancellationToken);
            if (await ScriptChecks.LinkProblemAsync(db, caller, monitoringTemplates, cancellationToken) is { } scriptProblem)
            {
                return ServiceResult<Guid>.Fail(scriptProblem);
            }

            await ClientTemplateSync.ApplyAsync(db, client, now, cancellationToken);
        }
        else
        {
            db.Sites.Add(new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = DefaultSiteName, CreatedAt = now, UpdatedAt = now });
        }

        var (_, tagsAfter) = await TagService.ApplyAsync(db, client.Id, tagNames, now, cancellationToken);

        // Action1 follows the clients (0.6.0): the workers create the organization and map it.
        var follow = await IntegrationFollow.ActiveAsync(db, cancellationToken);
        if (follow is { } integrationId)
        {
            db.IntegrationOperations.Add(IntegrationFollow.Operation(integrationId, IntegrationOperationKind.CreateTenant, client.Id,
                string.Empty, string.Empty, client.Name, now));
        }

        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ClientCreated, "Client", client.Id.ToString(), client.Id,
            new { client.Code, client.Name, ClientTemplate = templateName, Tags = tagsAfter }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (follow is not null)
        {
            await IntegrationFollow.NotifyAsync(_bus, _logger, cancellationToken);
        }

        return ServiceResult<Guid>.Ok(client.Id);
    }

    public async Task<ServiceResult> RenameAsync(Caller caller, Guid clientId, string? name, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ClientsEdit))
        {
            return ServiceResult.Forbidden();
        }

        var cleanName = ServiceSupport.Clean(name);
        if (cleanName is null || cleanName.Length > 200)
        {
            return ServiceResult.Fail("Enter a client name of at most 200 characters.");
        }

        if (caller.Scope.SeesClient(clientId) && !caller.HasWholeClient(clientId))
        {
            return ServiceResult.Fail(ServiceResult.WholeClientProblem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var client = await db.Clients.SingleOrDefaultAsync(c => c.Id == clientId, cancellationToken);
        if (client is null)
        {
            return ServiceResult.NotFound("client");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var previous = client.Name;
        client.Name = cleanName;
        client.UpdatedAt = now;
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ClientUpdated, "Client", client.Id.ToString(), client.Id,
            new { client.Code, From = previous, To = cleanName }), now));
        await db.SaveChangesAsync(cancellationToken);
        if (previous != cleanName && await IntegrationFollow.ActiveAsync(db, cancellationToken) is not null)
        {
            // The workers compare the name with what Action1 last got and rename the organization.
            await IntegrationFollow.NotifyAsync(_bus, _logger, cancellationToken);
        }

        return ServiceResult.Ok();
    }

    /// <summary>
    /// Stops following the client template. Sites and links stay; template-sourced links become manual, so later template
    /// changes no longer apply to this client.
    /// </summary>
    public async Task<ServiceResult> DetachFromTemplateAsync(Caller caller, Guid clientId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ClientsEdit))
        {
            return ServiceResult.Forbidden();
        }

        if (caller.Scope.SeesClient(clientId) && !caller.HasWholeClient(clientId))
        {
            return ServiceResult.Fail(ServiceResult.WholeClientProblem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var client = await db.Clients.SingleOrDefaultAsync(c => c.Id == clientId, cancellationToken);
        if (client is null)
        {
            return ServiceResult.NotFound("client");
        }

        if (client.ClientTemplateId is null)
        {
            return ServiceResult.Ok();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var templateId = client.ClientTemplateId;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        client.ClientTemplateId = null;
        client.UpdatedAt = now;
        await ClientTemplateSync.ApplyAsync(db, client, now, cancellationToken);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ClientDetachedFromTemplate, "Client", client.Id.ToString(), client.Id,
            new { client.Code, ClientTemplateId = templateId }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// What following <paramref name="templateId"/> would change on a client that follows no client template (0.9.0); nothing is changed.
    /// The same checks as <see cref="FollowTemplateAsync"/>, so the dialog refuses before the user confirms.
    /// </summary>
    public async Task<ServiceResult<FollowTemplatePreview>> PreviewFollowTemplateAsync(Caller caller, Guid clientId, Guid templateId,
        CancellationToken cancellationToken = default)
    {
        await using var db = _dbFactory.Create(caller.Scope);
        var (client, problem) = await FollowTargetAsync(db, caller, clientId, cancellationToken);
        if (problem is not null)
        {
            return ServiceResult<FollowTemplatePreview>.Fail(problem.Problem!);
        }

        var plan = await ClientTemplateFollow.PlanAsync(db, client!.Id, templateId, cancellationToken);
        if (plan is null)
        {
            return ServiceResult<FollowTemplatePreview>.NotFound("client template");
        }

        if (FollowPlanProblem(caller, plan) is { } planProblem)
        {
            return ServiceResult<FollowTemplatePreview>.Fail(planProblem);
        }

        return await ScriptChecks.LinkProblemAsync(db, caller, plan.AddedMonitoringTemplates, cancellationToken) is { } scriptProblem
            ? ServiceResult<FollowTemplatePreview>.Fail(scriptProblem)
            : ServiceResult<FollowTemplatePreview>.Ok(plan.Preview);
    }

    /// <summary>
    /// Makes a client that follows no client template follow one (0.9.0), as if it had been created from it: its sites with the name of a
    /// template site are adopted, the missing ones created, the others left alone (<see cref="ClientTemplateFollow"/>). Its own links that
    /// are the same as the template's become the template's; the ones that differ stay its own and win, unless
    /// <paramref name="replaceDifferent"/> replaces them by the template's. Needs to edit the client and its links, to see client
    /// templates, to create sites when the template adds one, the whole client, View scripts and Run scripts when it links a monitoring
    /// template with a script check, and to approve scripts when endpoints would leave a policy that requires approval.
    /// </summary>
    /// <param name="fingerprint">Of the preview the user confirmed (<see cref="FollowTemplatePreview.Fingerprint"/>): anything else is refused.</param>
    public async Task<ServiceResult> FollowTemplateAsync(Caller caller, Guid clientId, Guid templateId, bool replaceDifferent, string? fingerprint,
        CancellationToken cancellationToken = default)
    {
        await using var db = _dbFactory.Create(caller.Scope);
        var (client, problem) = await FollowTargetAsync(db, caller, clientId, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var guarded = await ScriptApprovalGuard.BeforeAsync(db, caller, r => r.ClientId == clientId, cancellationToken);
        var plan = await ClientTemplateFollow.PlanAsync(db, client!.Id, templateId, cancellationToken);
        if (plan is null)
        {
            return ServiceResult.NotFound("client template");
        }

        if (FollowPlanProblem(caller, plan) is { } planProblem)
        {
            return ServiceResult.Fail(planProblem);
        }

        if (await ScriptChecks.LinkProblemAsync(db, caller, plan.AddedMonitoringTemplates, cancellationToken) is { } scriptProblem)
        {
            return ServiceResult.Fail(scriptProblem);
        }

        if (!string.Equals(plan.Preview.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return ServiceResult.Fail("The client template or the client changed after this preview was made, so nothing was changed. Choose the template again to see what it changes now.");
        }

        plan.Prepare(replaceDifferent);
        client.ClientTemplateId = templateId;
        client.UpdatedAt = now;
        await ClientTemplateSync.ApplyAsync(db, client, now, cancellationToken);
        var preview = plan.Preview;
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ClientFollowedTemplate, "Client", client.Id.ToString(), client.Id, new
        {
            client.Code,
            ClientTemplate = preview.TemplateName,
            preview.AdoptedSites,
            preview.NewSites,
            SameLinks = preview.SameLinks,
            ReplacedLinks = replaceDifferent ? preview.DifferentLinks.Count : 0,
            KeptOwnLinks = replaceDifferent ? 0 : preview.DifferentLinks.Count
        }), now));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            return ServiceResult.Fail("The client or its sites changed while following the client template. Refresh the page and try again.");
        }

        if (await ScriptApprovalGuard.LosesApprovalAsync(db, guarded, cancellationToken))
        {
            return ServiceResult.Fail(ScriptApprovalGuard.Problem);
        }

        await transaction.CommitAsync(cancellationToken);
        // Patch policies may have changed, and Action1 may follow the new sites: the workers catch up.
        await IntegrationFollow.NotifyAsync(_bus, _logger, cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>The client to follow a template, tracked, or the problem: permissions, the whole client, and no template yet.</summary>
    private static async Task<(Client? Client, ServiceResult? Problem)> FollowTargetAsync(FleetoDbContext db, Caller caller, Guid clientId,
        CancellationToken cancellationToken)
    {
        if (!caller.Has(Permissions.ClientsEdit) || !caller.Has(Permissions.LinksEdit) || !caller.Has(Permissions.ClientTemplatesView))
        {
            return (null, ServiceResult.Forbidden());
        }

        if (caller.Scope.SeesClient(clientId) && !caller.HasWholeClient(clientId))
        {
            return (null, ServiceResult.Fail(ServiceResult.WholeClientProblem));
        }

        var client = await db.Clients.SingleOrDefaultAsync(c => c.Id == clientId, cancellationToken);
        if (client is null)
        {
            return (null, ServiceResult.NotFound("client"));
        }

        if (client.ClientTemplateId is { } current)
        {
            var name = await db.ClientTemplates.Where(t => t.Id == current).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken);
            return (null, ServiceResult.Fail(
                $"Client {client.Code} already follows client template {name}. Detach it from that template first to follow another one."));
        }

        return (client, null);
    }

    private static string? FollowPlanProblem(Caller caller, ClientTemplateFollow plan) =>
        plan.Preview.NewSites.Count > 0 && !caller.Has(Permissions.SitesCreate)
            ? $"Client template {plan.Preview.TemplateName} would create sites ({string.Join(", ", plan.Preview.NewSites)}), and you may not create sites. Ask an admin."
            : null;

    /// <summary>
    /// Deletes the client and, through cascading foreign keys, every site, endpoint and all other data of the client.
    /// The caller must type the client code. Revocations are published so the gateway drops live agent connections.
    /// </summary>
    /// <summary>
    /// Deletes a client with all of its sites and endpoints. With <paramref name="uninstallAgents"/>, the agent and watchdog of every
    /// endpoint remove themselves when they next connect (0.6.0).
    /// </summary>
    public async Task<ServiceResult> DeleteAsync(Caller caller, Guid clientId, string? typedCode, bool uninstallAgents = false,
        CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ClientsDelete))
        {
            return ServiceResult.Forbidden();
        }

        if (caller.Scope.SeesClient(clientId) && !caller.HasWholeClient(clientId))
        {
            return ServiceResult.Fail(ServiceResult.WholeClientProblem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var client = await db.Clients.SingleOrDefaultAsync(c => c.Id == clientId, cancellationToken);
        if (client is null)
        {
            return ServiceResult.NotFound("client");
        }

        if (!string.Equals(ClientCode.Normalize(typedCode), client.Code, StringComparison.Ordinal))
        {
            return ServiceResult.Fail($"Type the client code {client.Code} to confirm the deletion.");
        }

        await using var exclusions = await GroupExcludeGuard.ClientAsync(_dbFactory, caller, clientId, cancellationToken);
        if (exclusions.Problem is { } groupProblem)
        {
            return ServiceResult.Fail(groupProblem);
        }

        // Every endpoint of the client locked like fleeto-signer locks one to issue a certificate (EndpointRevocationService.LockAsync):
        // a certificate issued in flight is committed first, so it goes with the client and the uninstall below knows it.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "Endpoints" WHERE "ClientId" = {clientId} ORDER BY "Id" FOR NO KEY UPDATE""", cancellationToken);
        var endpointIds = await db.Endpoints.Where(e => e.ClientId == clientId).Select(e => e.Id).ToListAsync(cancellationToken);
        var siteCount = await db.Sites.CountAsync(s => s.ClientId == clientId, cancellationToken);
        var now = _time.GetUtcNow().UtcDateTime;

        // Action1 follows the clients (0.6.0): the organization goes too. Action1 itself refuses while it holds endpoints.
        var follow = await IntegrationFollow.ActiveAsync(db, cancellationToken);
        if (follow is { } integrationId &&
            await db.IntegrationMappings.AsNoTracking().FirstOrDefaultAsync(m => m.IntegrationId == integrationId && m.ClientId == clientId,
                cancellationToken) is { } mapping)
        {
            db.IntegrationOperations.Add(IntegrationFollow.Operation(integrationId, IntegrationOperationKind.DeleteTenant, null,
                mapping.ExternalTenantId, string.Empty, string.IsNullOrEmpty(mapping.ExternalTenantName) ? client.Name : mapping.ExternalTenantName, now));
        }
        else
        {
            follow = null;
        }

        if (uninstallAgents)
        {
            // Before the endpoints and their certificates go with the client.
            var endpoints = await db.Endpoints.AsNoTracking().Where(e => e.ClientId == clientId).ToListAsync(cancellationToken);
            await AgentUninstallRequests.AddAsync(db, caller, endpoints, now, cancellationToken);
        }

        db.Clients.Remove(client);
        // ClientId stays null on purpose: the client no longer exists, the entry belongs to the instance.
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ClientDeleted, "Client", client.Id.ToString(), null,
            new { client.Code, client.Name, Sites = siteCount, Endpoints = endpointIds.Count }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (follow is not null)
        {
            await IntegrationFollow.NotifyAsync(_bus, _logger, cancellationToken);
        }

        foreach (var endpointId in endpointIds)
        {
            try
            {
                await _bus.PublishAsync(NotificationChannels.Revocations, endpointId.ToString(), cancellationToken);
                await _bus.PublishAsync(NotificationChannels.EndpointStatus, endpointId.ToString(), cancellationToken);
            }
            catch (Exception ex)
            {
                // The deletion is committed; the gateway's periodic allow-list reload drops the connection anyway.
                _logger.LogWarning(ex, "Could not publish the revocation of endpoint {EndpointId} after deleting client {ClientId}", endpointId, clientId);
            }
        }

        return ServiceResult.Ok();
    }
}
