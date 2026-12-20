using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Fleeto.Infrastructure.StatusPages;
using Fleeto.StatusPages;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Web.Services;

/// <summary>A status page in the list. <see cref="ClientName"/> is null for the general page.</summary>
public sealed record StatusPageListItem(Guid Id, Guid? ClientId, string? ClientCode, string? ClientName, string Title, DateTime? PublishedAt, int Components,
    int WithoutSource, int OpenIncidents);

public sealed record StatusPageInput(string Title, StatusPageLanguage Language, string TimeZone);

public sealed record StatusSourceView(Guid EndpointId, string Hostname, Guid? CheckDefinitionId, string? CheckName);

public sealed record StatusTargetView(StatusTargetKind Kind, string Address, int? Port);

/// <param name="Status">The status now, or null while it is not measured.</param>
/// <param name="UptimePercent">Over the days of the last 90 that were measured.</param>
public sealed record StatusComponentView(Guid Id, string Name, ComponentDownRule DownRule, ServiceStatus? Status, DateTime AddedAt, decimal? UptimePercent,
    IReadOnlyList<StatusSourceView> Endpoints, IReadOnlyList<StatusTargetView> Targets)
{
    /// <summary>Nothing is behind it any more, so it is not on the public page.</summary>
    public bool WithoutSource => Endpoints.Count == 0 && Targets.Count == 0;
}

public sealed record StatusEventTextView(string Text, DateTime WrittenAt);

/// <param name="Automatic">Fleeto opened it from the measurements.</param>
public sealed record StatusEventView(Guid Id, StatusEventKind Kind, string Title, string? ComponentName, DateTime StartsAt, DateTime? EndsAt, bool Automatic,
    DateTime? CorrectedAt, bool CorrectedByUser, string? CorrectionComment, IReadOnlyList<StatusEventTextView> Texts);

/// <param name="Address">The public address, or null without a domain in the settings of the status host.</param>
public sealed record StatusPageDetail(Guid Id, Guid? ClientId, string? ClientCode, string? ClientName, string Title, StatusPageLanguage Language, string TimeZone,
    DateTime? PublishedAt, string? Address, IReadOnlyList<StatusComponentView> Components, IReadOnlyList<StatusEventView> Events, PageLayout? Layout);

/// <summary>What the layout editor works on: the page with its layout as it is now, and the components that can be placed.</summary>
/// <param name="Stored">The layout in the database, to notice that somebody else changed it; null for one list.</param>
/// <param name="Content">The whole page with its status now, for the live preview.</param>
public sealed record StatusLayoutEdit(string Title, bool Published, PageLayout? Stored, IReadOnlyList<StatusLayoutComponent> Components, PageContent Content);

/// <param name="OnPage">False while it was never measured or nothing is behind it: it has a place, and visitors do not see it yet.</param>
public sealed record StatusLayoutComponent(Guid Id, string Name, bool OnPage);

/// <summary>One of several components added at once, each resting on a whole endpoint.</summary>
public sealed record StatusEndpointInput(Guid EndpointId, string Name);

/// <summary>An endpoint a component can rest on, with the checks that reported a result on it.</summary>
public sealed record StatusSourceOption(Guid EndpointId, string Hostname, string SiteName, string? ClientCode, IReadOnlyList<StatusCheckOption> Checks);

public sealed record StatusCheckOption(Guid CheckDefinitionId, string Name);

public sealed record StatusSourceInput(Guid EndpointId, Guid? CheckDefinitionId);

public sealed record StatusComponentInput(string Name, ComponentDownRule DownRule, IReadOnlyList<StatusSourceInput> Endpoints, IReadOnlyList<StatusTargetView> Targets);

public sealed record StatusMaintenanceInput(string Title, string Text, Guid? ComponentId, DateTime StartsAt, DateTime EndsAt);

/// <summary>
/// The public status pages (0.9.0, STATUS-PAGES.md): pages, components, incidents, planned maintenance and public texts. The page of a client
/// needs the whole client, the general page groups that give every client. Only names and texts written here ever leave the instance.
/// </summary>
public sealed partial class StatusPageService
{
    public const int MaxSources = 20;

    /// <summary>How many endpoints a search shows.</summary>
    public const int MaxSourceOptions = 50;
    public static readonly TimeSpan MaxPlanAhead = TimeSpan.FromDays(365);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly SettingsStore _settings;
    private readonly TimeProvider _time;

    public StatusPageService(IFleetoDbContextFactory dbFactory, SettingsStore settings, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The time zones a page can have, by their IANA name.</summary>
    public static IReadOnlyList<string> TimeZones { get; } =
        [.. TimeZoneInfo.GetSystemTimeZones().Select(z => z.HasIanaId ? z.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(z.Id, out var iana) ? iana : null)
            .OfType<string>().Append("Europe/Brussels").Append("Europe/Amsterdam").Append("Europe/Paris").Append("Etc/UTC").Distinct().Order(StringComparer.Ordinal)];

    public async Task<IReadOnlyList<StatusPageListItem>> ListAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.StatusPagesView);
        await using var db = _dbFactory.Create(caller.Scope);
        var pages = await (from page in db.StatusPages.AsNoTracking()
                           where page.DeletedAt == null
                           join client in db.Clients on page.ClientId equals client.Id into clients
                           from client in clients.DefaultIfEmpty()
                           select new StatusPageListItem(page.Id, page.ClientId, client!.Code, client.Name, page.Title, page.PublishedAt,
                               db.StatusComponents.Count(c => c.StatusPageId == page.Id && c.RemovedAt == null),
                               db.StatusComponents.Count(c => c.StatusPageId == page.Id && c.RemovedAt == null
                                   && !db.StatusComponentEndpoints.Any(s => s.StatusComponentId == c.Id) && !db.StatusTargets.Any(t => t.StatusComponentId == c.Id)),
                               db.StatusEvents.Count(e => e.StatusPageId == page.Id && e.Kind == StatusEventKind.Incident && e.EndsAt == null)))
            .ToListAsync(cancellationToken);
        return [.. pages.OrderBy(p => p.ClientId is not null).ThenBy(p => p.ClientCode, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The clients without a page the caller may make one for; a null id is the general page.</summary>
    public async Task<IReadOnlyList<(Guid? ClientId, string Name)>> ListWithoutPageAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.StatusPagesManage);
        await using var db = _dbFactory.Create(caller.Scope);
        var taken = await db.StatusPages.AsNoTracking().Where(p => p.DeletedAt == null).Select(p => p.ClientId).ToListAsync(cancellationToken);
        var clients = await db.Clients.AsNoTracking().OrderBy(c => c.Code).Select(c => new { c.Id, c.Code, c.Name }).ToListAsync(cancellationToken);
        var result = new List<(Guid?, string)>();
        if (caller.Scope.AllClients && !taken.Contains(null))
        {
            result.Add((null, "General page, for services every client uses"));
        }

        result.AddRange(clients.Where(c => caller.HasWholeClient(c.Id) && !taken.Contains(c.Id)).Select(c => ((Guid?)c.Id, $"{c.Code} · {c.Name}")));
        return result;
    }

    public async Task<StatusPageDetail?> GetAsync(Caller caller, Guid pageId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.StatusPagesView);
        await using var db = _dbFactory.Create(caller.Scope);
        if (await LoadAsync(db, caller, pageId, cancellationToken) is not { } page)
        {
            return null;
        }

        var client = page.ClientId is { } clientId
            ? await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => new { c.Code, c.Name }).SingleOrDefaultAsync(cancellationToken) : null;
        var components = await db.StatusComponents.AsNoTracking().Where(c => c.StatusPageId == pageId).OrderBy(c => c.Position).ThenBy(c => c.AddedAt).ToListAsync(cancellationToken);
        var ids = components.Where(c => c.RemovedAt is null).Select(c => c.Id).ToList();
        var endpoints = (await (from source in db.StatusComponentEndpoints.AsNoTracking()
                                join endpoint in db.Endpoints on source.EndpointId equals endpoint.Id
                                join check in db.CheckDefinitions on source.CheckDefinitionId equals check.Id into checks
                                from check in checks.DefaultIfEmpty()
                                where ids.Contains(source.StatusComponentId)
                                orderby endpoint.Hostname
                                select new { source.StatusComponentId, View = new StatusSourceView(endpoint.Id, endpoint.Hostname, source.CheckDefinitionId, check!.Name) })
            .ToListAsync(cancellationToken)).ToLookup(s => s.StatusComponentId, s => s.View);
        var targets = (await db.StatusTargets.AsNoTracking().Where(t => ids.Contains(t.StatusComponentId)).OrderBy(t => t.Address).ToListAsync(cancellationToken))
            .ToLookup(t => t.StatusComponentId, t => new StatusTargetView(t.Kind, t.Address, t.Port));
        var status = await db.StatusPeriods.AsNoTracking().Where(p => ids.Contains(p.StatusComponentId) && p.EndedAt == null)
            .ToDictionaryAsync(p => p.StatusComponentId, p => p.Status, cancellationToken);
        var content = (await StatusPageContents.BuildAsync(db, [page], new StatusPageLook(), Now, cancellationToken))[pageId];
        var uptime = content.Components.ToDictionary(c => c.Id, c => c.UptimePercent);

        var since = Now.AddDays(-StatusProtocol.MaxDays);
        var events = await db.StatusEvents.AsNoTracking().Where(e => e.StatusPageId == pageId && (e.EndsAt == null || e.EndsAt >= since))
            .OrderByDescending(e => e.StartsAt).Take(500).ToListAsync(cancellationToken);
        var eventIds = events.Select(e => e.Id).ToList();
        var texts = (await db.StatusEventTexts.AsNoTracking().Where(t => eventIds.Contains(t.StatusEventId)).OrderByDescending(t => t.WrittenAt).ToListAsync(cancellationToken))
            .ToLookup(t => t.StatusEventId, t => new StatusEventTextView(t.Text, t.WrittenAt));
        var names = components.ToDictionary(c => c.Id, c => c.Name);
        return new StatusPageDetail(page.Id, page.ClientId, client?.Code, client?.Name, page.Title, page.Language, page.TimeZone, page.PublishedAt,
            await AddressAsync(page.Path, cancellationToken),
            [.. components.Where(c => c.RemovedAt is null).Select(c => new StatusComponentView(c.Id, c.Name, c.DownRule,
                status.TryGetValue(c.Id, out var current) ? current : null, c.AddedAt, uptime.GetValueOrDefault(c.Id), [.. endpoints[c.Id]], [.. targets[c.Id]]))],
            [.. events.Select(e => new StatusEventView(e.Id, e.Kind, e.Title, e.StatusComponentId is { } id ? names.GetValueOrDefault(id) : null, e.StartsAt, e.EndsAt,
                e.Kind == StatusEventKind.Incident && e.CreatedByUserId is null, e.CorrectedAt, e.CorrectedByUserId is not null, e.CorrectionComment, [.. texts[e.Id]]))],
            StatusPageContents.LayoutOf(page));
    }

    /// <summary>For the layout editor. Null when the page is not there for the caller.</summary>
    public async Task<StatusLayoutEdit?> GetLayoutAsync(Caller caller, Guid pageId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.StatusPagesManage);
        await using var db = _dbFactory.Create(caller.Scope);
        if (await LoadAsync(db, caller, pageId, cancellationToken) is not { } page)
        {
            return null;
        }

        var look = await _settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook, cancellationToken) ?? new StatusPageLook();
        var content = (await StatusPageContents.BuildAsync(db, [page], look, Now, cancellationToken))[pageId];
        var shown = content.Components.Select(c => c.Id).ToHashSet();
        var components = await OnPage(db, pageId).AsNoTracking().OrderBy(c => c.Position).ThenBy(c => c.AddedAt).Select(c => new { c.Id, c.Name }).ToListAsync(cancellationToken);
        return new StatusLayoutEdit(page.Title, page.PublishedAt is not null, StatusPageContents.LayoutOf(page),
            [.. components.Select(c => new StatusLayoutComponent(c.Id, c.Name, shown.Contains(c.Id)))], content);
    }

    /// <summary>
    /// Arranges the page; null puts it back to one list. Refused when the stored layout is not <paramref name="before"/> any more, so two people
    /// never undo each other's work without knowing. The order of the components follows, for a status host that does not know layouts.
    /// </summary>
    public Task<ServiceResult> SaveLayoutAsync(Caller caller, Guid pageId, PageLayout? layout, PageLayout? before, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (Json(StatusPageContents.LayoutOf(page)) != Json(before))
            {
                return ServiceResult.Fail("Somebody else changed the layout of this page in the meantime. Refresh the page and make your changes again.");
            }

            if (layout is not null && PageLayoutRules.Refuse(layout) is { } problem)
            {
                return ServiceResult.Fail(problem);
            }

            var components = await OnPage(db, pageId).OrderBy(c => c.Position).ThenBy(c => c.AddedAt).ToListAsync(cancellationToken);
            var fitted = layout is null ? null : PageLayoutRules.Fit(layout, [.. components.Select(c => c.Id)]);
            page.Layout = Json(fitted);
            if (fitted is not null)
            {
                Place(components, fitted);
            }

            Audit(db, caller, AuditActions.StatusPageLayoutChanged, page, new { page.Title, Layout = fitted });
            return ServiceResult.Ok();
        }, cancellationToken);

    private static IQueryable<StatusComponent> OnPage(FleetoDbContext db, Guid pageId) => db.StatusComponents.Where(c => c.StatusPageId == pageId && c.RemovedAt == null);

    private static string? Json(PageLayout? layout) => layout is null ? null : Encoding.UTF8.GetString(StatusProtocol.Serialize(layout));

    private static void Place(List<StatusComponent> components, PageLayout layout)
    {
        var byId = components.ToDictionary(c => c.Id);
        foreach (var (id, index) in PageLayoutRules.Order(layout).Select((id, index) => (id, index)))
        {
            byId[id].Position = index;
        }
    }

    /// <summary>
    /// The public name of an endpoint by a pattern: <c>{number}</c> is the last number in the first part of the host name, so LS-ALM-17.example.be
    /// with "Virtual Machine {number}" is "Virtual Machine 17". Empty when the pattern asks for a number the host name does not have.
    /// </summary>
    public static string NameFor(string pattern, string hostname)
    {
        var number = LastNumber().Match(hostname.Split('.')[0]);
        return !pattern.Contains(NumberToken, StringComparison.OrdinalIgnoreCase) ? pattern.Trim()
            : number.Success ? pattern.Replace(NumberToken, number.Value, StringComparison.OrdinalIgnoreCase).Trim() : string.Empty;
    }

    public const string NumberToken = "{number}";

    [GeneratedRegex(@"[0-9]+(?=[^0-9]*$)", RegexOptions.CultureInvariant)]
    private static partial Regex LastNumber();

    /// <summary>Adds a component per endpoint, all or none, in one section of the layout when there is one.</summary>
    public Task<ServiceResult> AddEndpointsAsync(Caller caller, Guid pageId, IReadOnlyList<StatusEndpointInput> input, int? section = null,
        CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            var added = input.Select(i => i with { Name = i.Name.Trim() }).ToList();
            if (added.Count == 0 || added.DistinctBy(i => i.EndpointId).Count() != added.Count)
            {
                return ServiceResult.Fail("Choose at least one endpoint, and each one once.");
            }

            if (added.Any(i => !StatusMessageRules.IsLine(i.Name, StatusComponent.MaxNameLength)))
            {
                return ServiceResult.Fail($"Give every component a name of at most {StatusComponent.MaxNameLength} characters on one line.");
            }

            var components = await OnPage(db, pageId).OrderBy(c => c.Position).ThenBy(c => c.AddedAt).ToListAsync(cancellationToken);
            if (added.Select(i => i.Name).Concat(components.Select(c => c.Name)).GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1 && added.Any(i => i.Name.Equals(g.Key, StringComparison.OrdinalIgnoreCase))) is { } twice)
            {
                return ServiceResult.Fail(string.Create(CultureInfo.InvariantCulture, $"{twice.Key} would be on the page {twice.Count()} times. Give every component a name of its own."));
            }

            if (components.Count + added.Count > StatusProtocol.MaxComponents)
            {
                return ServiceResult.Fail($"A page holds at most {StatusProtocol.MaxComponents} components, and {components.Count} are on it. Choose fewer.");
            }

            var sources = added.Select(i => new StatusSourceInput(i.EndpointId, null)).ToList();
            if (await SourceProblemAsync(db, page, sources, cancellationToken) is { } refused)
            {
                return ServiceResult.Fail(refused);
            }

            var clients = await ClientsOfAsync(db, sources, cancellationToken);
            var position = components.Select(c => c.Position).DefaultIfEmpty(-1).Max();
            var created = added.Select(i => new StatusComponent
            {
                Id = Guid.NewGuid(), StatusPageId = pageId, ClientId = page.ClientId, AddedAt = Now, Name = i.Name, Position = ++position
            }).ToList();
            db.StatusComponents.AddRange(created);
            if (StatusPageContents.LayoutOf(page) is { } layout)
            {
                if (section is { } index && index >= 0 && index < layout.Sections.Count)
                {
                    layout = layout with
                    {
                        Sections = [.. layout.Sections.Select((s, i) => i != index ? s : s with { Tiles = [.. s.Tiles, .. created.Select(c => new PageTile { Components = [c.Id] })] })]
                    };
                }

                List<StatusComponent> all = [.. components, .. created];
                layout = PageLayoutRules.Fit(layout, [.. all.Select(c => c.Id)]);
                page.Layout = Json(layout);
                Place(all, layout);
            }

            await db.SaveChangesAsync(cancellationToken);
            foreach (var (component, source) in created.Zip(sources))
            {
                db.StatusComponentEndpoints.Add(new StatusComponentEndpoint
                {
                    Id = Guid.NewGuid(), StatusComponentId = component.Id, ClientId = clients[source.EndpointId], EndpointId = source.EndpointId
                });
                Audit(db, caller, AuditActions.StatusComponentAdded, page, new
                {
                    ComponentId = component.Id, component.Name, DownRule = component.DownRule.ToString(), Endpoints = new[] { new { source.EndpointId, source.CheckDefinitionId } },
                    Targets = Array.Empty<object>()
                });
            }

            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>The page as a visitor sees it, made by the code that makes the public one. Null when the caller cannot see the page.</summary>
    public async Task<(RenderedPage Page, string? Logo)?> PreviewAsync(Caller caller, Guid pageId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.StatusPagesView);
        await using var db = _dbFactory.Create(caller.Scope);
        if (await LoadAsync(db, caller, pageId, cancellationToken) is not { } page)
        {
            return null;
        }

        var look = await _settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook, cancellationToken) ?? new StatusPageLook();
        var content = (await StatusPageContents.BuildAsync(db, [page], look, Now, cancellationToken))[pageId];
        return (PageRenderer.Render(content, Now, PageNotice.None, look.Logo is null ? null : $"/status-pages/{pageId}/preview/logo", Now), look.Logo);
    }

    /// <summary>A new page is a draft: nothing of it leaves the instance.</summary>
    public async Task<ServiceResult<Guid>> CreateAsync(Caller caller, Guid? clientId, StatusPageInput input, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.StatusPagesManage))
        {
            return ServiceResult<Guid>.Forbidden();
        }

        if (Problem(input) is { } problem)
        {
            return ServiceResult<Guid>.Fail(problem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        string? code = null;
        if (clientId is { } id)
        {
            code = await db.Clients.AsNoTracking().Where(c => c.Id == id).Select(c => c.Code).SingleOrDefaultAsync(cancellationToken);
            if (code is null)
            {
                return ServiceResult<Guid>.NotFound("client");
            }

            if (!caller.HasWholeClient(id))
            {
                return ServiceResult<Guid>.Fail(ServiceResult.WholeClientProblem);
            }
        }
        else if (!caller.Scope.AllClients)
        {
            return ServiceResult<Guid>.Forbidden();
        }

        var page = new StatusPage
        {
            Id = Guid.NewGuid(), ClientId = clientId, Title = input.Title.Trim(), Language = input.Language, TimeZone = input.TimeZone,
            Path = code is null ? string.Empty : StatusPageRules.NewPath(code), CreatedAt = Now
        };
        db.StatusPages.Add(page);
        Audit(db, caller, AuditActions.StatusPageCreated, page, new { page.Title, Language = page.Language.ToString(), page.TimeZone });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ServiceResult<Guid>.Fail("There is a status page for this client already. Refresh the page.");
        }

        return ServiceResult<Guid>.Ok(page.Id);
    }

    public Task<ServiceResult> UpdateAsync(Caller caller, Guid pageId, StatusPageInput input, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, (db, page) =>
        {
            if (Problem(input) is { } problem)
            {
                return Task.FromResult(ServiceResult.Fail(problem));
            }

            (page.Title, page.Language, page.TimeZone) = (input.Title.Trim(), input.Language, input.TimeZone);
            Audit(db, caller, AuditActions.StatusPageUpdated, page, new { page.Title, Language = page.Language.ToString(), page.TimeZone });
            return Task.FromResult(ServiceResult.Ok());
        }, cancellationToken);

    /// <summary>Puts the page on the status host with the next snapshot.</summary>
    public Task<ServiceResult> PublishAsync(Caller caller, Guid pageId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken) is not { IsComplete: true })
            {
                return ServiceResult.Fail("No status host is set. An admin sets it in Settings, Status host, before a page can be published.");
            }

            var names = await db.StatusComponents.Where(c => c.StatusPageId == pageId && c.RemovedAt == null).OrderBy(c => c.Position).Select(c => c.Name).ToListAsync(cancellationToken);
            if (names.Count == 0)
            {
                return ServiceResult.Fail("The page has no components yet. Add one before publishing it.");
            }

            page.PublishedAt ??= Now;
            Audit(db, caller, AuditActions.StatusPagePublished, page, new { page.Title, Components = names });
            return ServiceResult.Ok();
        }, cancellationToken);

    public Task<ServiceResult> UnpublishAsync(Caller caller, Guid pageId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, (db, page) =>
        {
            page.PublishedAt = null;
            Audit(db, caller, AuditActions.StatusPageUnpublished, page, new { page.Title });
            return Task.FromResult(ServiceResult.Ok());
        }, cancellationToken);

    /// <summary>The old address answers 404 as soon as the next snapshot arrives. The audit log holds that it changed, never the address.</summary>
    public Task<ServiceResult> RenewAddressAsync(Caller caller, Guid pageId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (page.ClientId is not { } clientId)
            {
                return ServiceResult.Fail("The general page has no secret address.");
            }

            page.Path = StatusPageRules.NewPath(await db.Clients.Where(c => c.Id == clientId).Select(c => c.Code).SingleAsync(cancellationToken));
            Audit(db, caller, AuditActions.StatusPageAddressRenewed, page, new { page.Title });
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>The page disappears from the status host; the history of its components stays in the instance.</summary>
    public Task<ServiceResult> DeleteAsync(Caller caller, Guid pageId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, (db, page) =>
        {
            (page.PublishedAt, page.DeletedAt) = (null, Now);
            Audit(db, caller, AuditActions.StatusPageDeleted, page, new { page.Title });
            return Task.FromResult(ServiceResult.Ok());
        }, cancellationToken);

    /// <summary>The managed endpoints a component of this page can rest on.</summary>
    public async Task<IReadOnlyList<StatusSourceOption>> ListSourcesAsync(Caller caller, Guid pageId, string? search, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.StatusPagesManage);
        await using var db = _dbFactory.Create(caller.Scope);
        if (await LoadAsync(db, caller, pageId, cancellationToken) is not { } page)
        {
            return [];
        }

        var term = search?.Trim();
        var pattern = string.IsNullOrEmpty(term) ? null : $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
        var endpoints = await (from endpoint in db.Endpoints.AsNoTracking()
                               join site in db.Sites on endpoint.SiteId equals site.Id
                               join client in db.Clients on endpoint.ClientId equals client.Id
                               where endpoint.Tier == EndpointTier.Managed && (page.ClientId == null || endpoint.ClientId == page.ClientId)
                                     && (pattern == null || EF.Functions.ILike(endpoint.Hostname, pattern))
                               orderby endpoint.Hostname
                               select new { endpoint.Id, endpoint.Hostname, Site = site.Name, client.Code }).Take(MaxSourceOptions).ToListAsync(cancellationToken);
        var ids = endpoints.Select(e => e.Id).ToList();
        var checks = (await (from state in db.CheckStates.AsNoTracking()
                             join check in db.CheckDefinitions on state.CheckDefinitionId equals check.Id
                             where ids.Contains(state.EndpointId)
                             select new { state.EndpointId, check.Id, check.Name }).Distinct().ToListAsync(cancellationToken))
            .ToLookup(c => c.EndpointId);
        return [.. endpoints.Select(e => new StatusSourceOption(e.Id, e.Hostname, e.Site, page.ClientId is null ? e.Code : null,
            [.. checks[e.Id].OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(c => new StatusCheckOption(c.Id, c.Name))]))];
    }

    /// <summary>Adds a component, or changes one. Its history starts when it is added.</summary>
    public Task<ServiceResult> SaveComponentAsync(Caller caller, Guid pageId, Guid? componentId, StatusComponentInput input, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            var sources = input.Endpoints.Distinct().ToList();
            var targets = input.Targets.Select(t => t with { Address = t.Address.Trim(), Port = t.Kind == StatusTargetKind.Tcp ? t.Port : null }).Distinct().ToList();
            if (!StatusMessageRules.IsLine(input.Name.Trim(), StatusComponent.MaxNameLength))
            {
                return ServiceResult.Fail($"Give the component a name of at most {StatusComponent.MaxNameLength} characters on one line.");
            }

            if (sources.Count + targets.Count is 0 or > MaxSources)
            {
                return ServiceResult.Fail($"Choose 1 to {MaxSources} endpoints, checks or addresses for the component.");
            }

            if (targets.Select(TargetProblem).FirstOrDefault(p => p is not null) is { } problem)
            {
                return ServiceResult.Fail(problem);
            }

            if (await SourceProblemAsync(db, page, sources, cancellationToken) is { } refused)
            {
                return ServiceResult.Fail(refused);
            }

            StatusComponent? component;
            if (componentId is { } id)
            {
                component = await db.StatusComponents.SingleOrDefaultAsync(c => c.Id == id && c.StatusPageId == pageId && c.RemovedAt == null, cancellationToken);
                if (component is null)
                {
                    return ServiceResult.NotFound("component");
                }
            }
            else
            {
                var positions = await db.StatusComponents.Where(c => c.StatusPageId == pageId && c.RemovedAt == null).Select(c => c.Position).ToListAsync(cancellationToken);
                if (positions.Count >= StatusProtocol.MaxComponents)
                {
                    return ServiceResult.Fail($"A page holds at most {StatusProtocol.MaxComponents} components. Remove one first.");
                }

                component = new StatusComponent
                {
                    Id = Guid.NewGuid(), StatusPageId = pageId, ClientId = page.ClientId, AddedAt = Now, Position = positions.DefaultIfEmpty(-1).Max() + 1
                };
                db.StatusComponents.Add(component);
            }

            // Across the whole instance: the status host takes no more than this from one instance.
            var elsewhere = await db.StatusTargets.IgnoreQueryFilters().CountAsync(t => t.StatusComponentId != component.Id
                && db.StatusComponents.IgnoreQueryFilters().Any(c => c.Id == t.StatusComponentId && c.RemovedAt == null
                    && db.StatusPages.IgnoreQueryFilters().Any(p => p.Id == c.StatusPageId && p.DeletedAt == null)), cancellationToken);
            if (elsewhere + targets.Count > StatusProtocol.MaxTargets)
            {
                return ServiceResult.Fail($"An instance measures at most {StatusProtocol.MaxTargets} addresses, and {elsewhere} are in use. Remove some first.");
            }

            (component.Name, component.DownRule) = (input.Name.Trim(), input.DownRule);
            await db.SaveChangesAsync(cancellationToken);

            var oldSources = await db.StatusComponentEndpoints.Where(s => s.StatusComponentId == component.Id).ToListAsync(cancellationToken);
            db.StatusComponentEndpoints.RemoveRange(oldSources.Where(s => !sources.Contains(new StatusSourceInput(s.EndpointId, s.CheckDefinitionId))));
            var clients = await ClientsOfAsync(db, sources, cancellationToken);
            foreach (var source in sources.Where(s => !oldSources.Any(o => o.EndpointId == s.EndpointId && o.CheckDefinitionId == s.CheckDefinitionId)))
            {
                db.StatusComponentEndpoints.Add(new StatusComponentEndpoint
                {
                    Id = Guid.NewGuid(), StatusComponentId = component.Id, ClientId = clients[source.EndpointId], EndpointId = source.EndpointId,
                    CheckDefinitionId = source.CheckDefinitionId
                });
            }

            // An address that stays keeps its row, and with it what was measured.
            var oldTargets = await db.StatusTargets.Where(t => t.StatusComponentId == component.Id).ToListAsync(cancellationToken);
            db.StatusTargets.RemoveRange(oldTargets.Where(t => !targets.Contains(new StatusTargetView(t.Kind, t.Address, t.Port))));
            foreach (var target in targets.Where(t => !oldTargets.Any(o => o.Kind == t.Kind && o.Address == t.Address && o.Port == t.Port)))
            {
                db.StatusTargets.Add(new StatusTarget
                {
                    Id = Guid.NewGuid(), StatusComponentId = component.Id, ClientId = page.ClientId, Kind = target.Kind, Address = target.Address, Port = target.Port
                });
            }

            Audit(db, caller, componentId is null ? AuditActions.StatusComponentAdded : AuditActions.StatusComponentUpdated, page, new
            {
                ComponentId = component.Id, component.Name, DownRule = component.DownRule.ToString(),
                Endpoints = sources.Select(s => new { s.EndpointId, s.CheckDefinitionId }),
                Targets = targets.Select(t => new { Kind = t.Kind.ToString(), t.Address, t.Port })
            });
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>Takes a component off the page. Its history stays in the instance.</summary>
    public Task<ServiceResult> RemoveComponentAsync(Caller caller, Guid pageId, Guid componentId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            var component = await db.StatusComponents.SingleOrDefaultAsync(c => c.Id == componentId && c.StatusPageId == pageId && c.RemovedAt == null, cancellationToken);
            if (component is null)
            {
                return ServiceResult.NotFound("component");
            }

            component.RemovedAt = Now;
            Audit(db, caller, AuditActions.StatusComponentRemoved, page, new { ComponentId = component.Id, component.Name });
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>Puts the components in this order.</summary>
    public Task<ServiceResult> OrderComponentsAsync(Caller caller, Guid pageId, IReadOnlyList<Guid> order, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (page.Layout is not null)
            {
                return ServiceResult.Fail("This page has a layout, which decides the order. Change it there.");
            }

            foreach (var component in await db.StatusComponents.Where(c => c.StatusPageId == pageId && c.RemovedAt == null).ToListAsync(cancellationToken))
            {
                var index = order.ToList().IndexOf(component.Id);
                component.Position = index < 0 ? order.Count : index;
            }

            return ServiceResult.Ok();
        }, cancellationToken);

    public Task<ServiceResult> PlanMaintenanceAsync(Caller caller, Guid pageId, StatusMaintenanceInput input, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (EventProblem(input.Title, input.Text, textRequired: false) is { } problem)
            {
                return ServiceResult.Fail(problem);
            }

            // A minute of room: the form takes whole minutes. Never in the past, because that would hide downtime.
            if (input.StartsAt < Now.AddMinutes(-1) || input.EndsAt <= input.StartsAt || input.StartsAt > Now + MaxPlanAhead || input.EndsAt - input.StartsAt > TimeSpan.FromDays(7))
            {
                return ServiceResult.Fail("Planned maintenance starts now or later, within a year, and lasts at most 7 days.");
            }

            if (input.ComponentId is { } id && !await HasComponentAsync(db, pageId, id, cancellationToken))
            {
                return ServiceResult.NotFound("component");
            }

            Add(db, caller, page, StatusEventKind.Maintenance, input.Title, input.Text, input.ComponentId, input.StartsAt, input.EndsAt, AuditActions.StatusMaintenancePlanned);
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>Another end for maintenance that is not over yet. What ended stays as it was: extending it afterwards would hide downtime.</summary>
    public Task<ServiceResult> ChangeMaintenanceEndAsync(Caller caller, Guid pageId, Guid eventId, DateTime endsAt, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (await EventAsync(db, pageId, eventId, StatusEventKind.Maintenance, cancellationToken) is not { } item)
            {
                return ServiceResult.NotFound("maintenance");
            }

            if (item.EndsAt <= Now)
            {
                return ServiceResult.Fail("This maintenance is over, so its end cannot change any more.");
            }

            if (endsAt < Now.AddMinutes(-1) || endsAt <= item.StartsAt || endsAt - item.StartsAt > TimeSpan.FromDays(7))
            {
                return ServiceResult.Fail("The end lies after the start and after now, and maintenance lasts at most 7 days.");
            }

            var before = item.EndsAt;
            item.EndsAt = endsAt;
            Audit(db, caller, AuditActions.StatusMaintenanceChanged, page, new { EventId = item.Id, item.Title, Before = before, After = endsAt });
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>Takes back maintenance that did not start, or ends one that lasts.</summary>
    public Task<ServiceResult> EndMaintenanceAsync(Caller caller, Guid pageId, Guid eventId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (await EventAsync(db, pageId, eventId, StatusEventKind.Maintenance, cancellationToken) is not { } item || item.EndsAt <= Now)
            {
                return ServiceResult.NotFound("maintenance");
            }

            var cancelled = item.StartsAt >= Now;
            if (cancelled)
            {
                db.StatusEvents.Remove(item);
            }
            else
            {
                item.EndsAt = Now;
            }

            Audit(db, caller, cancelled ? AuditActions.StatusMaintenanceCancelled : AuditActions.StatusMaintenanceChanged, page,
                new { EventId = item.Id, item.Title, item.StartsAt, item.EndsAt });
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>An incident a user writes. It adds an explanation and never changes the status of a component.</summary>
    public Task<ServiceResult> WriteIncidentAsync(Caller caller, Guid pageId, string title, string text, Guid? componentId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (EventProblem(title, text, textRequired: true) is { } problem)
            {
                return ServiceResult.Fail(problem);
            }

            if (componentId is { } id && !await HasComponentAsync(db, pageId, id, cancellationToken))
            {
                return ServiceResult.NotFound("component");
            }

            Add(db, caller, page, StatusEventKind.Incident, title, text, componentId, Now, null, AuditActions.StatusIncidentWritten);
            return ServiceResult.Ok();
        }, cancellationToken);

    public Task<ServiceResult> AddTextAsync(Caller caller, Guid pageId, Guid eventId, string text, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (await EventAsync(db, pageId, eventId, null, cancellationToken) is not { } item)
            {
                return ServiceResult.NotFound("incident");
            }

            if (!StatusMessageRules.IsText(Clean(text)))
            {
                return ServiceResult.Fail(TextProblem);
            }

            if (await db.StatusEventTexts.CountAsync(t => t.StatusEventId == eventId, cancellationToken) >= StatusProtocol.MaxTextsPerEvent)
            {
                return ServiceResult.Fail($"At most {StatusProtocol.MaxTextsPerEvent} texts fit with one incident.");
            }

            AddText(db, caller, item, text);
            Audit(db, caller, AuditActions.StatusTextAdded, page, new { EventId = item.Id, item.Title, Text = Clean(text) });
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>Ends an incident a user wrote. One that Fleeto opened ends by itself when the service works again.</summary>
    public Task<ServiceResult> EndIncidentAsync(Caller caller, Guid pageId, Guid eventId, CancellationToken cancellationToken = default) =>
        ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (await EventAsync(db, pageId, eventId, StatusEventKind.Incident, cancellationToken) is not { } item || item.EndsAt is not null)
            {
                return ServiceResult.NotFound("open incident");
            }

            if (item.CreatedByUserId is null)
            {
                return ServiceResult.Fail("Fleeto opened this incident from its measurements and ends it when the service works again.");
            }

            item.EndsAt = Now;
            Audit(db, caller, AuditActions.StatusIncidentEnded, page, new { EventId = item.Id, item.Title });
            return ServiceResult.Ok();
        }, cancellationToken);

    /// <summary>Marks a closed incident as a measurement error, with a comment, or undoes that.</summary>
    public async Task<ServiceResult> CorrectAsync(Caller caller, Guid pageId, Guid eventId, string? comment, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.StatusPagesCorrect))
        {
            return ServiceResult.Forbidden();
        }

        return await ChangeAsync(caller, pageId, async (db, page) =>
        {
            if (await EventAsync(db, pageId, eventId, StatusEventKind.Incident, cancellationToken) is not { } item)
            {
                return ServiceResult.NotFound("incident");
            }

            if (item.EndsAt is null)
            {
                return ServiceResult.Fail("This incident is still open. Correct it once it has ended.");
            }

            if (item is { CorrectedAt: not null, CorrectedByUserId: null })
            {
                return ServiceResult.Fail("Fleeto corrected this incident itself, with results that arrived later.");
            }

            var reason = comment?.Trim();
            if (comment is not null && (reason!.Length is 0 or > StatusEvent.MaxCommentLength))
            {
                return ServiceResult.Fail($"Say why this was a measurement error, in at most {StatusEvent.MaxCommentLength} characters.");
            }

            item.CorrectedAt = comment is null ? null : Now;
            item.CorrectedByUserId = comment is null ? null : caller.UserId;
            item.CorrectionComment = reason;
            Audit(db, caller, comment is null ? AuditActions.StatusCorrectionUndone : AuditActions.StatusIncidentCorrected, page,
                new { EventId = item.Id, item.Title, item.StartsAt, item.EndsAt, Comment = reason });
            return ServiceResult.Ok();
        }, cancellationToken, Permissions.StatusPagesCorrect);
    }

    /// <summary>
    /// The components these endpoints are behind, for the confirmation of a switch to agent-only, a move or a deletion. Names of pages the
    /// caller cannot see are only counted.
    /// </summary>
    public async Task<string?> DescribeUseAsync(Caller caller, IReadOnlyCollection<Guid> endpointIds, CancellationToken cancellationToken = default)
    {
        await using var db = _dbFactory.Create(caller.Scope);
        var componentIds = await db.StatusComponentEndpoints.AsNoTracking().Where(s => endpointIds.Contains(s.EndpointId)).Select(s => s.StatusComponentId).Distinct()
            .ToListAsync(cancellationToken);
        var names = await db.StatusComponents.AsNoTracking()
            .Where(c => componentIds.Contains(c.Id) && c.RemovedAt == null && db.StatusPages.Any(p => p.Id == c.StatusPageId && p.DeletedAt == null))
            .OrderBy(c => c.Name).Select(c => c.Name).ToListAsync(cancellationToken);
        if (componentIds.Count == 0)
        {
            return null;
        }

        if (names.Count == 0)
        {
            return "It is behind a component of a status page and leaves it.";
        }

        return $"It leaves {(names.Count == 1 ? "the component" : "the components")} {string.Join(", ", names.Select(n => $"\"{n}\""))} of the status page. A component without anything behind it disappears from the public page.";
    }

    private const string TextProblem = "Write a public text of at most 2,000 characters, as plain text.";

    private async Task<ServiceResult> ChangeAsync(Caller caller, Guid pageId, Func<FleetoDbContext, StatusPage, Task<ServiceResult>> change,
        CancellationToken cancellationToken, string permission = Permissions.StatusPagesManage)
    {
        if (!caller.Has(permission))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // One change at a time per page, so two people never both pass a limit.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"status-page:" + pageId}, 0))", cancellationToken);
        if (await LoadAsync(db, caller, pageId, cancellationToken) is not { } page)
        {
            return ServiceResult.NotFound("status page");
        }

        var result = await change(db, page);
        if (result.Success)
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return result;
    }

    /// <summary>The page when the caller has all of its client, or every client for the general page.</summary>
    private static async Task<StatusPage?> LoadAsync(FleetoDbContext db, Caller caller, Guid pageId, CancellationToken cancellationToken)
    {
        var page = await db.StatusPages.SingleOrDefaultAsync(p => p.Id == pageId && p.DeletedAt == null, cancellationToken);
        return page is not null && (page.ClientId is { } clientId ? caller.HasWholeClient(clientId) : caller.Scope.AllClients) ? page : null;
    }

    private async Task<string?> AddressAsync(string path, CancellationToken cancellationToken) =>
        await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken) is { Domain.Length: > 0 } host ? $"https://{host.Domain}/{path}" : null;

    private static async Task<string?> SourceProblemAsync(FleetoDbContext db, StatusPage page, List<StatusSourceInput> sources, CancellationToken cancellationToken)
    {
        var ids = sources.Select(s => s.EndpointId).Distinct().ToList();
        var endpoints = await db.Endpoints.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.ClientId, e.Hostname, e.Tier }).ToListAsync(cancellationToken);
        if (endpoints.Count != ids.Count || (page.ClientId is { } clientId && endpoints.Any(e => e.ClientId != clientId)))
        {
            return "An endpoint of this component no longer exists here. Open the component again and choose another one.";
        }

        if (endpoints.FirstOrDefault(e => e.Tier != EndpointTier.Managed) is { } agentOnly)
        {
            return $"{agentOnly.Hostname} is agent-only. Switch it to managed before it can be behind a component.";
        }

        foreach (var source in sources.Where(s => s.CheckDefinitionId is not null))
        {
            if (!await db.CheckStates.AnyAsync(s => s.EndpointId == source.EndpointId && s.CheckDefinitionId == source.CheckDefinitionId, cancellationToken))
            {
                return "A check of this component does not run on its endpoint any more. Open the component again and choose another one.";
            }
        }

        return null;
    }

    private static async Task<Dictionary<Guid, Guid>> ClientsOfAsync(FleetoDbContext db, List<StatusSourceInput> sources, CancellationToken cancellationToken)
    {
        var ids = sources.Select(s => s.EndpointId).Distinct().ToList();
        return await db.Endpoints.AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.ClientId, cancellationToken);
    }

    /// <summary>The address itself is judged here; what a name leads to is judged on every measurement.</summary>
    internal static string? TargetProblem(StatusTargetView target)
    {
        var measuring = new MeasuringTarget
        {
            Id = Guid.Empty,
            Kind = target.Kind switch { StatusTargetKind.Http => TargetKind.Http, StatusTargetKind.Tcp => TargetKind.Tcp, _ => TargetKind.Ping },
            Address = target.Address,
            Port = target.Port
        };
        if (!StatusMessageRules.IsTarget(measuring))
        {
            return target.Kind switch
            {
                StatusTargetKind.Http => "Enter the full address of the web site, for example https://www.example.be/.",
                StatusTargetKind.Tcp => "Enter a host name or address, and a port from 1 to 65535.",
                _ => "Enter a host name or address to ping."
            };
        }

        var host = target.Kind == StatusTargetKind.Http ? new Uri(target.Address).Host.Trim('[', ']') : target.Address;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var address) && !NetworkAddressPolicy.IsPublic(address))
            ? $"{host} is not a public address, so it cannot be measured from outside. Use a check on an endpoint for a service inside the network."
            : null;
    }

    private static string? Problem(StatusPageInput input) =>
        !StatusMessageRules.IsLine(input.Title.Trim(), StatusPage.MaxTitleLength) ? $"Give the page a title of at most {StatusPage.MaxTitleLength} characters on one line."
        : !Enum.IsDefined(input.Language) || !TimeZoneInfo.TryFindSystemTimeZoneById(input.TimeZone, out _) ? "Choose a language and a time zone for the page."
        : null;

    private static string? EventProblem(string title, string text, bool textRequired) =>
        !StatusMessageRules.IsLine(title.Trim(), StatusEvent.MaxTitleLength) ? $"Give it a title of at most {StatusEvent.MaxTitleLength} characters on one line."
        : (textRequired || !string.IsNullOrWhiteSpace(text)) && !StatusMessageRules.IsText(Clean(text)) ? TextProblem
        : null;

    private static string Clean(string text) => text.ReplaceLineEndings("\n").Trim();

    private static Task<bool> HasComponentAsync(FleetoDbContext db, Guid pageId, Guid componentId, CancellationToken cancellationToken) =>
        db.StatusComponents.AnyAsync(c => c.Id == componentId && c.StatusPageId == pageId && c.RemovedAt == null, cancellationToken);

    private static Task<StatusEvent?> EventAsync(FleetoDbContext db, Guid pageId, Guid eventId, StatusEventKind? kind, CancellationToken cancellationToken) =>
        db.StatusEvents.SingleOrDefaultAsync(e => e.Id == eventId && e.StatusPageId == pageId && (kind == null || e.Kind == kind), cancellationToken);

    private void Add(FleetoDbContext db, Caller caller, StatusPage page, StatusEventKind kind, string title, string text, Guid? componentId, DateTime startsAt,
        DateTime? endsAt, string action)
    {
        var item = new StatusEvent
        {
            Id = Guid.NewGuid(), StatusPageId = page.Id, ClientId = page.ClientId, StatusComponentId = componentId, Kind = kind, Title = title.Trim(),
            StartsAt = startsAt, EndsAt = endsAt, CreatedByUserId = caller.UserId, CreatedAt = Now
        };
        db.StatusEvents.Add(item);
        if (!string.IsNullOrWhiteSpace(text))
        {
            AddText(db, caller, item, text);
        }

        Audit(db, caller, action, page, new { EventId = item.Id, item.Title, ComponentId = componentId, Text = Clean(text), StartsAt = startsAt, EndsAt = endsAt });
    }

    private void AddText(FleetoDbContext db, Caller caller, StatusEvent item, string text) => db.StatusEventTexts.Add(new StatusEventText
    {
        Id = Guid.NewGuid(), StatusEventId = item.Id, ClientId = item.ClientId, Text = Clean(text), WrittenAt = Now, WrittenByUserId = caller.UserId
    });

    private void Audit(FleetoDbContext db, Caller caller, string action, StatusPage page, object details) =>
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(action, "StatusPage", page.Id.ToString(), page.ClientId, details), Now));
}
