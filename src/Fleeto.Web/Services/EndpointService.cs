using System.Text.Json;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Components.Shared;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

public sealed record EndpointDetail(
    Guid Id, string Hostname, Guid ClientId, string ClientCode, string ClientName, Guid SiteId, string SiteName,
    bool IsOnline, EndpointTier Tier, EndpointSource Source, EndpointClass DetectedClass, EndpointClass? ClassOverride,
    string OsPlatform, string OsName, string OsVersion, string Architecture, string AgentVersion,
    DateTime EnrolledAt, DateTime? LastSeenAt, long ConfigVersion, long AppliedConfigVersion,
    int ActiveCertificates, DateTime? CertificateExpiresAt, int OpenAlertCount, int HeldAlertCount, IReadOnlyList<SiteOption> ClientSites,
    string? PublicIpAddress, DateTime? PublicIpSeenAt, EffectiveMaintenance? Maintenance, bool OwnMaintenanceActive,
    bool WatchdogOnline = false, string WatchdogVersion = "", DateTime? WatchdogLastSeenAt = null,
    IReadOnlyList<EndpointComponentView>? Components = null, string? ReleaseVersion = null, ReleaseRingTiming? ReleaseRing = null,
    string? Description = null, bool Pending = false, PlannedRestartView? PlannedRestart = null,
    EndpointClass? UnconfirmedClass = null);

/// <summary>What the Edit dialog of an endpoint saves; each part only when it changed.</summary>
public sealed record EndpointEdit(EndpointClass? ClassOverride, bool ClassChanged, Guid SiteId, bool SiteChanged, string? Description,
    bool DescriptionChanged);

/// <summary>When the update ring of an endpoint gets the current release (0.2.2): its ring, the moment the ring reaches it, whether it is paused.</summary>
public sealed record ReleaseRingTiming(UpdateRing Ring, DateTime AvailableAt, bool Paused);

/// <summary>What an endpoint reports about one of its Fleeto services (0.2.1): its service state as the other service sees it, and its last update.</summary>
public sealed record EndpointComponentView(AgentComponent Component, ComponentServiceState ServiceState, string ServiceDetail, DateTime? ServiceStateAt,
    string UpdateVersion, ComponentUpdateState? UpdateState, string UpdateDetail, DateTime? UpdateAt,
    string? WaitVersion = null, ComponentUpdateWait? WaitReason = null, DateTime? WaitUntil = null, DateTime? WaitAt = null);

public sealed record SiteOption(Guid Id, string Name);

public enum EndpointStatusFilter
{
    All,
    Online,
    Offline,
    WithOpenAlerts,
    InMaintenance
}

/// <summary>Which endpoints the endpoint list shows: all clients, one client or one site, plus search and filters.</summary>
public sealed record EndpointListQuery(Guid? ClientId, Guid? SiteId, EndpointClass? Class, string? Search, EndpointStatusFilter Status,
    EndpointTier? Tier);

/// <param name="HeldUntil">The latest end of the holds of its unresolved alerts on hold, or null when none is on hold (decided 2026-10-18:
/// an endpoint whose only unresolved alerts are on hold shows like one in maintenance).</param>
public sealed record EndpointRow(Guid Id, string Hostname, Guid ClientId, string ClientCode, string ClientName, Guid SiteId, string SiteName,
    bool IsOnline, EndpointTier Tier, EndpointClass EffectiveClass, string OsName, string OsVersion, string AgentVersion, string LoggedOnUser,
    DateTime? LastSeenAt, int OpenAlertCount, bool HasCriticalAlert, EffectiveMaintenance? Maintenance = null, bool OwnMaintenanceActive = false,
    MaintenancePeriod? OwnMaintenance = null, string OsPlatform = "", string Desktop = "", DateTime? HeldUntil = null, string? Description = null,
    string? PublicIpAddress = null, EndpointRowExtras? Extras = null, bool Pending = false,
    PlannedRestartView? PlannedRestart = null);

/// <summary>
/// Data of the optional columns of the endpoint list (0.8.0) that come from the inventory and the patch state, read only when the
/// layout of the viewer shows one of them.
/// </summary>
/// <param name="IpAddresses">The IPv4 addresses of the network interfaces, the first one shown; empty without an inventory.</param>
/// <param name="FullestDrive">The drive with the least free space by percentage, or null without disks.</param>
/// <param name="Patches">The patch state, or null when Action1 reports none for the endpoint.</param>
public sealed record EndpointRowExtras(IReadOnlyList<string> IpAddresses, string? CpuModel, int CpuCores, long MemoryTotalBytes, DiskInfo? FullestDrive,
    DateTime? BootTime, EndpointRowPatches? Patches);

/// <param name="Engine">Who reported the state (0.9.0): Action1, or a scan of the Fleeto agent.</param>
/// <param name="NotCurrentReason">Why the state says nothing about now (after 0.9.1, <see cref="PatchStateRules"/>); null when it does.</param>
public sealed record EndpointRowPatches(PatchCoverage Coverage, int MissingCritical, int MissingOther, bool RebootRequired,
    PatchEngine Engine = PatchEngine.Action1, string? NotCurrentReason = null);

/// <summary>
/// One page of the endpoint list. Counts cover the whole scope and filters; <see cref="Rows"/> holds at most
/// <see cref="EndpointService.ListLimit"/> endpoints of the requested class.
/// </summary>
public sealed record EndpointListPage(IReadOnlyList<EndpointRow> Rows, int ServerCount, int WorkstationCount, bool Truncated)
{
    public int TotalCount => ServerCount + WorkstationCount;
}

/// <summary>Inventory items are agent data: every field has a default, so missing values never break a page.</summary>
public sealed class DiskInfo
{
    public string Mount { get; init; } = string.Empty;
    public string Filesystem { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
}

public sealed class NetworkInterfaceInfo
{
    public string Name { get; init; } = string.Empty;
    public string MacAddress { get; init; } = string.Empty;
    public List<string> IpAddresses { get; init; } = [];
}

public sealed class SoftwareInfo
{
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string InstallDate { get; init; } = string.Empty;
}

/// <param name="Action1AgentId">The Action1 agent installed on the endpoint (0.4.0); empty when there is none.</param>
/// <param name="Desktop">Whether the endpoint has a graphical desktop (0.6.0): graphical, none, or empty when the agent does not report it.</param>
public sealed record InventoryView(DateTime ReceivedAt, string Manufacturer, string Model, string SerialNumber, string CpuModel, int CpuCores,
    int CpuLogicalProcessors, long MemoryTotalBytes, DateTime? BootTime, string Domain, string LoggedOnUser,
    IReadOnlyList<DiskInfo> Disks, IReadOnlyList<NetworkInterfaceInfo> NetworkInterfaces, IReadOnlyList<SoftwareInfo> Software,
    string Action1AgentId, string Desktop = "");

public sealed record AlertView(Guid Id, Guid EndpointId, string Hostname, Guid ClientId, string ClientCode, AlertKind Kind, AlertSeverity Severity,
    AlertState State, string Title, string Detail, DateTime OpenedAt, DateTime UpdatedAt, DateTime? AcknowledgedAt, DateTime? ResolvedAt,
    string? ResolvedReason, DateTime? HeldUntil, Guid? CheckDefinitionId, string Target)
{
    /// <summary>True while the alert is on hold at <paramref name="now"/>.</summary>
    public bool IsHeld(DateTime now) => State != AlertState.Resolved && HeldUntil is { } until && until > now;
}

public sealed record EndpointEventView(long Id, EndpointEventKind Kind, string Detail, DateTime Time);

public sealed record AuditEntryView(long Id, DateTime Time, Guid? ClientId, AuditActorType ActorType, string ActorId, string ActorName,
    string Action, string TargetType, string TargetId, string DetailsJson, string? IpAddress);

/// <summary>Endpoint detail, inventory, checks and history, plus tier, class, site, revoke and delete operations.</summary>
public sealed class EndpointService
{
    private static readonly JsonSerializerOptions InventoryJson = new() { PropertyNameCaseInsensitive = true };

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly EndpointTierService _tiers;
    private readonly EndpointRevocationService _revocations;
    private readonly INotificationBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger<EndpointService> _logger;

    public EndpointService(IFleetoDbContextFactory dbFactory, EndpointTierService tiers, EndpointRevocationService revocations,
        INotificationBus bus, TimeProvider time, ILogger<EndpointService> logger)
    {
        _dbFactory = dbFactory;
        _tiers = tiers;
        _revocations = revocations;
        _bus = bus;
        _time = time;
        _logger = logger;
    }

    /// <summary>Rows shown at most in one endpoint list; beyond that the page asks to search or narrow the scope.</summary>
    public const int ListLimit = 500;

    /// <summary>
    /// The endpoint list of the clients workspace: all clients, one client or one site, filtered and searched in the
    /// database. Class counts ignore the class filter so the tabs show their totals.
    /// </summary>
    /// <param name="columns">The columns the viewer sees (0.8.0); inventory and patch data are read only for a layout that shows them.</param>
    public async Task<EndpointListPage> ListAsync(Caller caller, EndpointListQuery query, IReadOnlyCollection<string>? columns = null,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var endpoints = db.Endpoints.AsNoTracking();
        // Open alert counts leave out alerts on hold; without View alerts there are none, and the filter on them does nothing.
        var now = _time.GetUtcNow().UtcDateTime;
        var alerts = caller.Has(Permissions.AlertsView) ? db.Alerts : db.Alerts.Where(_ => false);
        var mayViewAlerts = caller.Has(Permissions.AlertsView);

        if (query.SiteId is { } siteId)
        {
            endpoints = endpoints.Where(e => e.SiteId == siteId);
        }
        else if (query.ClientId is { } clientId)
        {
            endpoints = endpoints.Where(e => e.ClientId == clientId);
        }

        if (ServiceSupport.Clean(query.Search) is { } term)
        {
            var pattern = ServiceSupport.LikePattern(term);
            endpoints = endpoints.Where(e => EF.Functions.ILike(e.Hostname, pattern, ServiceSupport.LikeEscape) ||
                                             (e.Description != null && EF.Functions.ILike(e.Description, pattern, ServiceSupport.LikeEscape)) ||
                                             EF.Functions.ILike(e.OsName, pattern, ServiceSupport.LikeEscape) ||
                                             (e.Inventory != null && EF.Functions.ILike(e.Inventory.LoggedOnUser, pattern, ServiceSupport.LikeEscape)));
        }

        endpoints = query.Status switch
        {
            EndpointStatusFilter.Online => endpoints.Where(e => e.IsOnline),
            EndpointStatusFilter.Offline => endpoints.Where(e => !e.IsOnline),
            EndpointStatusFilter.WithOpenAlerts when mayViewAlerts => endpoints.Where(e => db.Alerts.Any(a => a.EndpointId == e.Id && a.State != AlertState.Resolved &&
                                                                                      (a.HeldUntil == null || a.HeldUntil <= now))),
            EndpointStatusFilter.InMaintenance => endpoints.Where(MaintenanceRules.EndpointInMaintenance(now, db.MaintenanceWindowOccurrences, EffectivePolicies.Query(db))),
            _ => endpoints
        };

        if (query.Tier is { } tier)
        {
            endpoints = endpoints.Where(e => e.Tier == tier);
        }

        var counts = await endpoints
            .GroupBy(e => e.ClassOverride ?? e.DetectedClass)
            .Select(g => new { Class = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var serverCount = counts.Where(c => c.Class == EndpointClass.Server).Sum(c => c.Count);
        var workstationCount = counts.Where(c => c.Class == EndpointClass.Workstation).Sum(c => c.Count);

        if (query.Class is { } endpointClass)
        {
            endpoints = endpoints.Where(e => (e.ClassOverride ?? e.DetectedClass) == endpointClass);
        }

        var rows = await endpoints
            .OrderBy(e => e.Hostname).ThenBy(e => e.Id)
            .Take(ListLimit + 1)
            .Select(e => new
            {
                Row = new EndpointRow(
                e.Id,
                e.Hostname,
                e.ClientId,
                db.Clients.Where(c => c.Id == e.ClientId).Select(c => c.Code).FirstOrDefault() ?? string.Empty,
                db.Clients.Where(c => c.Id == e.ClientId).Select(c => c.Name).FirstOrDefault() ?? string.Empty,
                e.SiteId,
                e.Site!.Name,
                e.IsOnline,
                e.Tier,
                e.ClassOverride ?? e.DetectedClass,
                e.OsName,
                e.OsVersion,
                e.AgentVersion,
                e.Inventory != null ? e.Inventory.LoggedOnUser : string.Empty,
                e.LastSeenAt,
                alerts.Count(a => a.EndpointId == e.Id && a.State != AlertState.Resolved && (a.HeldUntil == null || a.HeldUntil <= now)),
                alerts.Any(a => a.EndpointId == e.Id && a.State != AlertState.Resolved && (a.HeldUntil == null || a.HeldUntil <= now) &&
                                   a.Severity == AlertSeverity.Critical), null, false, null, e.OsPlatform,
                e.Inventory != null ? e.Inventory.Desktop : string.Empty,
                alerts.Where(a => a.EndpointId == e.Id && a.State != AlertState.Resolved && a.HeldUntil != null && a.HeldUntil > now)
                    .Max(a => a.HeldUntil),
                e.Description,
                e.PublicIpAddress,
                null,
                e.ApprovalState == EndpointApprovalState.Pending, null),
                Own = new MaintenancePeriod(e.MaintenanceStartedAt, e.MaintenanceEndsAt, e.MaintenanceStartedByName, e.MaintenanceReason),
                Site = new MaintenancePeriod(e.Site.MaintenanceStartedAt, e.Site.MaintenanceEndsAt, e.Site.MaintenanceStartedByName, e.Site.MaintenanceReason),
                Client = new MaintenancePeriod(e.Site.Client!.MaintenanceStartedAt, e.Site.Client.MaintenanceEndsAt, e.Site.Client.MaintenanceStartedByName,
                    e.Site.Client.MaintenanceReason)
            })
            .ToListAsync(cancellationToken);

        var truncated = rows.Count > ListLimit;
        var ids = rows.Take(ListLimit).Select(r => r.Row.Id).ToList();
        var windows = await MaintenanceWindowSchedule.RunningByEndpointAsync(db, ids, now, cancellationToken);
        var extras = await LoadExtrasAsync(db, ids, columns, cancellationToken);
        var restarts = await EndpointRestartService.OpenAsync(db, ids, cancellationToken);
        var sweptAt = await GatewayLiveness.LiveSweptAtAsync(db, now, cancellationToken);
        var page = rows.Take(ListLimit).Select(r => r.Row with
        {
            LastSeenAt = GatewayOutageRules.LastSeen(r.Row.IsOnline, r.Row.LastSeenAt, sweptAt),
            Extras = extras.GetValueOrDefault(r.Row.Id),
            Maintenance = MaintenanceRules.Effective(r.Own, r.Site, r.Client, now, MaintenanceWindowSchedule.PeriodFor(windows, r.Row.Id, r.Row.EffectiveClass)),
            OwnMaintenanceActive = r.Own.IsActive(now),
            OwnMaintenance = r.Own,
            PlannedRestart = restarts.GetValueOrDefault(r.Row.Id)
        }).ToList();
        return new EndpointListPage(page, serverCount, workstationCount, truncated);
    }

    /// <summary>Columns whose data <see cref="LoadExtrasAsync"/> reads from the inventory.</summary>
    private static readonly HashSet<string> InventoryColumns =
        [EndpointColumns.IpAddress, EndpointColumns.Cpu, EndpointColumns.Memory, EndpointColumns.DiskFree, EndpointColumns.Uptime];

    /// <summary>
    /// The inventory and patch data of the optional columns (0.8.0) for one page of the list: one query each for the whole page, and
    /// only for the columns the viewer sees, so the default layout reads nothing more than before.
    /// </summary>
    private async Task<Dictionary<Guid, EndpointRowExtras>> LoadExtrasAsync(FleetoDbContext db, IReadOnlyList<Guid> ids,
        IReadOnlyCollection<string>? columns, CancellationToken cancellationToken)
    {
        var inventory = columns is not null && columns.Any(InventoryColumns.Contains);
        var patches = columns is not null && columns.Contains(EndpointColumns.Patches);
        if (ids.Count == 0 || (!inventory && !patches))
        {
            return [];
        }

        var snapshots = inventory
            ? await db.InventorySnapshots.AsNoTracking().Where(i => ids.Contains(i.EndpointId))
                .Select(i => new InventoryColumnsData(i.EndpointId, i.CpuModel, i.CpuCores, i.MemoryTotalBytes, i.BootTime, i.DisksJson,
                    i.NetworkInterfacesJson))
                .ToDictionaryAsync(i => i.EndpointId, cancellationToken)
            : [];
        var action1Enabled = patches && await PatchService.Action1EnabledAsync(db, cancellationToken);
        var now = _time.GetUtcNow().UtcDateTime;
        var states = patches
            // A Fleeto patch state whose scans never read the updates (0.9.0) is not shown as up to date.
            ? await db.EndpointPatchStates.AsNoTracking()
                .Where(p => ids.Contains(p.EndpointId) && (p.Engine == PatchEngine.Action1 || p.ProductLastSeenAt != null))
                .ToDictionaryAsync(p => p.EndpointId, p => new EndpointRowPatches(p.Coverage, p.MissingCritical, p.MissingOther, p.RebootRequired, p.Engine,
                    PatchStateRules.NotCurrentReason(p, action1Enabled, now)), cancellationToken)
            : [];
        var result = new Dictionary<Guid, EndpointRowExtras>();
        foreach (var id in ids)
        {
            var snapshot = snapshots.GetValueOrDefault(id);
            result[id] = new EndpointRowExtras(
                snapshot is null ? [] : Ipv4Addresses(ParseList<NetworkInterfaceInfo>(snapshot.NetworkInterfacesJson, id)),
                snapshot?.CpuModel,
                snapshot?.CpuCores ?? 0,
                snapshot?.MemoryTotalBytes ?? 0,
                snapshot is null ? null : ParseList<DiskInfo>(snapshot.DisksJson, id).Where(d => d.TotalBytes > 0).MinBy(d => (double)d.FreeBytes / d.TotalBytes),
                snapshot?.BootTime,
                states.GetValueOrDefault(id));
        }

        return result;
    }

    private sealed record InventoryColumnsData(Guid EndpointId, string CpuModel, int CpuCores, long MemoryTotalBytes, DateTime? BootTime,
        string DisksJson, string NetworkInterfacesJson);

    /// <summary>The IPv4 addresses of the interfaces, without loopback and link-local ones, in the order the agent reported them.</summary>
    internal static IReadOnlyList<string> Ipv4Addresses(IEnumerable<NetworkInterfaceInfo> interfaces) =>
        interfaces.SelectMany(n => n.IpAddresses)
            .Select(a => a.Split('/')[0])
            .Where(a => System.Net.IPAddress.TryParse(a, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                        !System.Net.IPAddress.IsLoopback(ip) && !a.StartsWith("169.254.", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>Changes the description of an endpoint (0.8.0); empty clears it. The audit entry holds its length, never its text.</summary>
    public async Task<ServiceResult> SetDescriptionAsync(Caller caller, Guid endpointId, string? description, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsEdit))
        {
            return ServiceResult.Forbidden();
        }

        var (value, problem) = EndpointDescriptionRules.Clean(description);
        if (problem is not null)
        {
            return ServiceResult.Fail(problem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult.NotFound("endpoint");
        }

        if (endpoint.Description == value)
        {
            return ServiceResult.Ok();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var previousLength = endpoint.Description?.Length ?? 0;
        endpoint.Description = value;
        endpoint.UpdatedAt = now;
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EndpointDescriptionChanged, "Endpoint", endpoint.Id.ToString(), endpoint.ClientId,
            new { endpoint.Hostname, FromLength = previousLength, ToLength = value?.Length ?? 0 }), now));
        await db.SaveChangesAsync(cancellationToken);
        await PublishStatusAsync(endpoint.Id, cancellationToken);
        return ServiceResult.Ok();
    }

    public async Task<EndpointDetail?> GetAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var now = _time.GetUtcNow().UtcDateTime;
        var alerts = caller.Has(Permissions.AlertsView) ? db.Alerts : db.Alerts.Where(_ => false);
        var endpoint = await db.Endpoints.AsNoTracking()
            .Where(e => e.Id == endpointId)
            .Select(e => new
            {
                Endpoint = e,
                SiteName = e.Site!.Name,
                ClientCode = db.Clients.Where(c => c.Id == e.ClientId).Select(c => c.Code).FirstOrDefault(),
                ClientName = db.Clients.Where(c => c.Id == e.ClientId).Select(c => c.Name).FirstOrDefault(),
                ActiveCertificates = db.AgentCertificates.Count(c => c.EndpointId == e.Id && c.RevokedAt == null && c.ExpiresAt > now),
                CertificateExpiresAt = db.AgentCertificates.Where(c => c.EndpointId == e.Id && c.RevokedAt == null)
                    .OrderByDescending(c => c.ExpiresAt).Select(c => (DateTime?)c.ExpiresAt).FirstOrDefault(),
                OpenAlerts = alerts.Count(a => a.EndpointId == e.Id && a.State != AlertState.Resolved && (a.HeldUntil == null || a.HeldUntil <= now)),
                HeldAlerts = alerts.Count(a => a.EndpointId == e.Id && a.State != AlertState.Resolved && a.HeldUntil != null && a.HeldUntil > now),
                Site = new MaintenancePeriod(e.Site.MaintenanceStartedAt, e.Site.MaintenanceEndsAt, e.Site.MaintenanceStartedByName, e.Site.MaintenanceReason),
                Client = new MaintenancePeriod(e.Site.Client!.MaintenanceStartedAt, e.Site.Client.MaintenanceEndsAt, e.Site.Client.MaintenanceStartedByName,
                    e.Site.Client.MaintenanceReason)
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return null;
        }

        var e = endpoint.Endpoint;
        var windows = await MaintenanceWindowSchedule.RunningByEndpointAsync(db, [e.Id], now, cancellationToken);
        var sites = await db.Sites.AsNoTracking().Where(s => s.ClientId == e.ClientId).OrderBy(s => s.Name)
            .Select(s => new SiteOption(s.Id, s.Name)).ToListAsync(cancellationToken);

        var components = await db.EndpointComponentStates.AsNoTracking().Where(c => c.EndpointId == e.Id).OrderBy(c => c.Component)
            .Select(c => new EndpointComponentView(c.Component, c.ServiceState, c.ServiceDetail, c.ServiceStateAt, c.UpdateVersion, c.UpdateState, c.UpdateDetail,
                c.UpdateAt, c.WaitVersion, c.WaitReason, c.WaitUntil, c.WaitAt))
            .ToListAsync(cancellationToken);
        var release = await db.AgentReleases.AsNoTracking().FirstOrDefaultAsync(r => r.IsCurrent, cancellationToken);
        ReleaseRingTiming? releaseRing = null;
        if (release is not null)
        {
            // The same effective ring as the gateway: the ring of the endpoint's effective policy.
            var ring = (await EffectivePolicies.LoadAsync(db, e.Id, cancellationToken))?.UpdateRing ?? UpdateRing.Standard;
            releaseRing = new ReleaseRingTiming(ring, UpdateRings.AvailableAt(release, ring), release.PausedAt is not null);
        }

        var lastSeen = GatewayOutageRules.LastSeen(e.IsOnline, e.LastSeenAt, await GatewayLiveness.LiveSweptAtAsync(db, now, cancellationToken));
        return new EndpointDetail(e.Id, e.Hostname, e.ClientId, endpoint.ClientCode ?? string.Empty, endpoint.ClientName ?? string.Empty, e.SiteId,
            endpoint.SiteName, e.IsOnline, e.Tier, e.Source, e.DetectedClass, e.ClassOverride, e.OsPlatform, e.OsName, e.OsVersion, e.Architecture,
            e.AgentVersion, e.EnrolledAt, lastSeen, e.ConfigVersion, e.AppliedConfigVersion, endpoint.ActiveCertificates,
            endpoint.CertificateExpiresAt, endpoint.OpenAlerts, endpoint.HeldAlerts, sites, e.PublicIpAddress, e.PublicIpSeenAt,
            MaintenanceRules.Effective(e.Maintenance, endpoint.Site, endpoint.Client, now, MaintenanceWindowSchedule.PeriodFor(windows, e.Id, e.EffectiveClass)),
            e.Maintenance.IsActive(now), e.WatchdogOnline, e.WatchdogVersion, e.WatchdogLastSeenAt, components, release?.Version, releaseRing,
            e.Description, e.ApprovalState == EndpointApprovalState.Pending,
            (await EndpointRestartService.OpenAsync(db, [e.Id], cancellationToken)).GetValueOrDefault(e.Id), e.UnconfirmedClass);
    }

    public async Task<InventoryView?> GetInventoryAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var snapshot = await db.InventorySnapshots.AsNoTracking().SingleOrDefaultAsync(i => i.EndpointId == endpointId, cancellationToken);
        if (snapshot is null)
        {
            return null;
        }

        return new InventoryView(snapshot.ReceivedAt, snapshot.Manufacturer, snapshot.Model, snapshot.SerialNumber, snapshot.CpuModel,
            snapshot.CpuCores, snapshot.CpuLogicalProcessors, snapshot.MemoryTotalBytes, snapshot.BootTime, snapshot.Domain, snapshot.LoggedOnUser,
            ParseList<DiskInfo>(snapshot.DisksJson, endpointId), ParseList<NetworkInterfaceInfo>(snapshot.NetworkInterfacesJson, endpointId),
            // The installed software is the Software tab (0.6.0): only with its permission.
            caller.Has(Permissions.SoftwareView) ? ParseList<SoftwareInfo>(snapshot.SoftwareJson, endpointId) : [],
            snapshot.Action1AgentId, snapshot.Desktop);
    }

    /// <summary>
    /// Alerts of this endpoint, newest first. <paramref name="search"/> matches the title, detail and resolve reason, over every
    /// alert the endpoint has had, not only the newest.
    /// </summary>
    public async Task<IReadOnlyList<AlertView>> GetAlertsAsync(Caller caller, Guid endpointId, int limit = 100, string? search = null,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.AlertsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var alerts = db.Alerts.AsNoTracking().Where(a => a.EndpointId == endpointId);
        if (SearchTerm(search) is { } term)
        {
            var pattern = ServiceSupport.LikePattern(term);
            alerts = alerts.Where(a => EF.Functions.ILike(a.Title, pattern, ServiceSupport.LikeEscape) ||
                                       EF.Functions.ILike(a.Detail, pattern, ServiceSupport.LikeEscape) ||
                                       (a.ResolvedReason != null && EF.Functions.ILike(a.ResolvedReason, pattern, ServiceSupport.LikeEscape)));
        }

        return await AlertService.Project(db, alerts.OrderByDescending(a => a.OpenedAt).ThenByDescending(a => a.Id).Take(Math.Clamp(limit, 1, 500)))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Connection events of this endpoint, newest first. <paramref name="search"/> matches the event and its detail.</summary>
    public async Task<IReadOnlyList<EndpointEventView>> GetEventsAsync(Caller caller, Guid endpointId, int limit = 100, string? search = null,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.HistoryView);
        await using var db = _dbFactory.Create(caller.Scope);
        var events = db.EndpointEvents.AsNoTracking().Where(e => e.EndpointId == endpointId);
        if (SearchTerm(search) is { } term)
        {
            var pattern = ServiceSupport.LikePattern(term);
            var kinds = Enum.GetValues<EndpointEventKind>().Where(k => Ui.EventLabel(k).Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            events = events.Where(e => EF.Functions.ILike(e.Detail, pattern, ServiceSupport.LikeEscape) || kinds.Contains(e.Kind));
        }

        return await events
            .OrderByDescending(e => e.Time).ThenByDescending(e => e.Id)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(e => new EndpointEventView(e.Id, e.Kind, e.Detail, e.Time))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Audit entries about this endpoint in the client it is in now, newest first: after a move to another client the entries of before stay
    /// with the old client. IP addresses are left out; the full audit log is for admins.
    /// <paramref name="search"/> matches who, the action and the details.
    /// </summary>
    public async Task<IReadOnlyList<AuditEntryView>> GetAuditAsync(Caller caller, Guid endpointId, int limit = 100, string? search = null,
        CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.HistoryView);
        await using var db = _dbFactory.Create(caller.Scope);
        var id = endpointId.ToString();
        // The start and the end of its remote sessions too (0.8.0): those entries are about the session, which names the endpoint.
        var sessions = db.RemoteSessions.Where(s => s.EndpointId == endpointId).Select(s => s.Id.ToString());
        var clientId = await db.Endpoints.Where(e => e.Id == endpointId).Select(e => (Guid?)e.ClientId).SingleOrDefaultAsync(cancellationToken);
        if (clientId is null)
        {
            return [];
        }

        var entries = db.AuditEntries.AsNoTracking().Where(a => a.ClientId == clientId && ((a.TargetType == "Endpoint" && a.TargetId == id) ||
            (a.TargetType == "RemoteSession" && (a.Action == AuditActions.RemoteSessionStarted || a.Action == AuditActions.RemoteSessionEnded) &&
             sessions.Contains(a.TargetId))));
        if (SearchTerm(search) is { } term)
        {
            var pattern = ServiceSupport.LikePattern(term);
            // The details are jsonb: searched as their text.
            entries = entries.Where(a => EF.Functions.ILike(a.ActorName, pattern, ServiceSupport.LikeEscape) ||
                                         EF.Functions.ILike(a.Action, pattern, ServiceSupport.LikeEscape) ||
                                         EF.Functions.ILike(Convert.ToString(a.DetailsJson)!, pattern, ServiceSupport.LikeEscape));
        }

        return await entries
            .OrderByDescending(a => a.Id)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(a => new AuditEntryView(a.Id, a.Time, a.ClientId, a.ActorType, a.ActorId, a.ActorName, a.Action, a.TargetType, a.TargetId,
                a.DetailsJson, null))
            .ToListAsync(cancellationToken);
    }

    /// <summary>The trimmed search term, or null when there is nothing to search for. At most 200 characters are used.</summary>
    private static string? SearchTerm(string? search) =>
        string.IsNullOrWhiteSpace(search) ? null : SafeText.Cut(search.Trim(), 200);

    /// <summary>
    /// Switches endpoints between agent-only and managed. The license problem text is returned verbatim. With
    /// <paramref name="removeAction1Agent"/>, an endpoint that goes to agent-only also loses its Action1 agent (0.6.0):
    /// patch management no longer covers it, and the agent would keep a place in the Action1 subscription.
    /// </summary>
    public async Task<ServiceResult<int>> SetTierAsync(Caller caller, IReadOnlyCollection<Guid> endpointIds, EndpointTier tier,
        bool removeAction1Agent = false, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsTier) || (removeAction1Agent && !caller.Has(Permissions.Action1AgentRemove)))
        {
            return ServiceResult<int>.Forbidden();
        }

        var ids = endpointIds.Distinct().ToList();
        var result = await _tiers.SetTierAsync(ids, tier, caller.ToActor(), cancellationToken);
        if (!result.Success)
        {
            return ServiceResult<int>.Fail(result.Problem ?? ServiceSupport.GenericProblem);
        }

        if (removeAction1Agent && tier == EndpointTier.AgentOnly)
        {
            // After the switch, which may be refused as a whole: the removal is only asked for what really left managed.
            await using var db = _dbFactory.Create(caller.Scope);
            var now = _time.GetUtcNow().UtcDateTime;
            foreach (var endpoint in await db.Endpoints.AsNoTracking().Where(e => ids.Contains(e.Id) && e.Tier == EndpointTier.AgentOnly)
                         .ToListAsync(cancellationToken))
            {
                if (await Action1Removal.OperationAsync(db, endpoint, now, cancellationToken) is { } operation)
                {
                    Action1Removal.Add(db, caller, endpoint, operation, "Switched to agent-only", now);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            await IntegrationFollow.NotifyAsync(_bus, _logger, cancellationToken);
        }

        return ServiceResult<int>.Ok(result.Changed);
    }

    /// <summary>
    /// True when Fleeto can have the Action1 agent of this endpoint removed through Action1 (0.6.0): Action1 reports the
    /// endpoint, or the Fleeto agent reports an Action1 agent on it and its client has an Action1 organization.
    /// </summary>
    public async Task<bool> HasAction1AgentAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ClientsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == endpointId, cancellationToken);
        return endpoint is not null && await Action1Removal.OperationAsync(db, endpoint, _time.GetUtcNow().UtcDateTime, cancellationToken) is not null;
    }

    /// <summary>
    /// Refresh on an endpoint (0.6.0): asks a live agent for a fresh inventory, at most once per
    /// <see cref="InventoryRefreshRules.Interval"/> per endpoint. Any user who can see the endpoint may ask, also for an agent-only
    /// one: the inventory is what such an endpoint shows anyway. True when the agent was asked; false when it is offline or was
    /// asked within the interval, and the page only reloads.
    /// </summary>
    public async Task<ServiceResult<bool>> RequestInventoryAsync(Caller caller, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ClientsView))
        {
            return ServiceResult<bool>.Forbidden();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var since = now - InventoryRefreshRules.Interval;
        await using var db = _dbFactory.Create(caller.Scope);
        var asked = await db.Endpoints
            .Where(e => e.Id == endpointId && e.IsOnline && (e.InventoryRequestedAt == null || e.InventoryRequestedAt <= since))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.InventoryRequestedAt, now), cancellationToken);
        if (asked == 0)
        {
            return await db.Endpoints.AnyAsync(e => e.Id == endpointId, cancellationToken)
                ? ServiceResult<bool>.Ok(false)
                : ServiceResult<bool>.NotFound("endpoint");
        }

        try
        {
            await _bus.PublishAsync(NotificationChannels.InventoryRequests, endpointId.ToString(), cancellationToken);
        }
        catch (Exception ex)
        {
            // The request is stored; the gateway also finds it when its notifications resume.
            _logger.LogWarning(ex, "Could not publish an inventory request for endpoint {EndpointId}", endpointId);
        }

        return ServiceResult<bool>.Ok(true);
    }

    /// <summary>Overrides the detected class, or clears the override (null).</summary>
    public async Task<ServiceResult> SetClassOverrideAsync(Caller caller, Guid endpointId, EndpointClass? classOverride,
        CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsEdit))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult.NotFound("endpoint");
        }

        if (endpoint.ClassOverride == classOverride)
        {
            return ServiceResult.Ok();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Another class can give the endpoint a policy that does not require approval of scripts (0.9.0).
        var guarded = await ScriptApprovalGuard.BeforeAsync(db, caller, r => r.EndpointId == endpointId, cancellationToken);
        var scripts = await ScriptPlacementGuard.BeforeAsync(db, caller, endpointId, cancellationToken);
        var previous = endpoint.ClassOverride;
        endpoint.ClassOverride = classOverride;
        endpoint.UpdatedAt = now;
        db.ConfigChangeEvents.Add(new ConfigChangeEvent { Scope = ConfigChangeScope.Endpoint, ScopeId = endpoint.Id, CreatedAt = now });
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EndpointClassChanged, "Endpoint", endpoint.Id.ToString(), endpoint.ClientId,
            new { endpoint.Hostname, From = previous?.ToString() ?? "Detected", To = classOverride?.ToString() ?? "Detected", Detected = endpoint.DetectedClass.ToString() }), now));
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
        await PublishStatusAsync(endpoint.Id, cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>Moves the endpoint to another site of the same client. To another client: <see cref="EndpointClientMoveService"/>.</summary>
    public async Task<ServiceResult> MoveAsync(Caller caller, Guid endpointId, Guid targetSiteId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsMove))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var endpoint = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == endpointId, cancellationToken);
        if (endpoint is null)
        {
            return ServiceResult.NotFound("endpoint");
        }

        if (endpoint.SiteId == targetSiteId)
        {
            return ServiceResult.Ok();
        }

        var target = await db.Sites.AsNoTracking().Where(s => s.Id == targetSiteId).Select(s => new { s.Id, s.ClientId, s.Name }).SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return ServiceResult.NotFound("site");
        }

        if (target.ClientId != endpoint.ClientId)
        {
            return ServiceResult.Fail("An endpoint can only move to another site of the same client. To move it to another client, choose Move to another client in its menu.");
        }

        // Who may approve a waiting endpoint is decided by its site, so moving one asks what approving asks, of both sites.
        if (endpoint.ApprovalState == EndpointApprovalState.Pending &&
            (!caller.HasWholeSite(endpoint.ClientId, endpoint.SiteId) || !caller.HasWholeSite(target.ClientId, target.Id)))
        {
            return ServiceResult.Fail(ServiceResult.WholeSiteProblem);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The other site can give the endpoint a policy that does not require approval of scripts (0.9.0).
        var guarded = await ScriptApprovalGuard.BeforeAsync(db, caller, r => r.EndpointId == endpointId, cancellationToken);
        var scripts = await ScriptPlacementGuard.BeforeAsync(db, caller, endpointId, cancellationToken);
        var previousSite = endpoint.SiteId;
        endpoint.SiteId = target.Id;
        endpoint.UpdatedAt = now;
        db.ConfigChangeEvents.Add(new ConfigChangeEvent { Scope = ConfigChangeScope.Endpoint, ScopeId = endpoint.Id, CreatedAt = now });
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.EndpointMoved, "Endpoint", endpoint.Id.ToString(), endpoint.ClientId,
            new { endpoint.Hostname, FromSiteId = previousSite, ToSiteId = target.Id, ToSite = target.Name }), now));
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
        await PublishStatusAsync(endpoint.Id, cancellationToken);

        // A group can give one site and not the other (0.9.0): who lost the endpoint has its remote session connections to it ended,
        // and the open pages of everyone the move can concern reload, as after a change to a group.
        List<Guid> affected;
        await using (var system = _dbFactory.CreateSystem())
        {
            affected = await AccessChanges.AffectedByMoveAsync(system, endpoint.Id, previousSite, target.Id, cancellationToken);
        }

        await AccessChanges.ApplyAsync(_dbFactory, _bus, _logger, affected, now, cancellationToken);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult> RevokeAsync(Caller caller, Guid endpointId, string? reason, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsRevoke))
        {
            return ServiceResult.Forbidden();
        }

        var cleanReason = ServiceSupport.Clean(reason);
        if (cleanReason is null)
        {
            return ServiceResult.Fail("Enter a reason for revoking the agent, for example a stolen laptop or a decommissioned server.");
        }

        if (cleanReason.Length > 500)
        {
            return ServiceResult.Fail("The reason can be at most 500 characters.");
        }

        return await _revocations.RevokeAsync(endpointId, cleanReason, caller.ToActor(), cancellationToken)
            ? ServiceResult.Ok()
            : ServiceResult.NotFound("endpoint");
    }

    /// <summary>
    /// Deletes the endpoint. With <paramref name="removeAction1Agent"/>, Action1 is asked to remove it too (0.6.0), which
    /// uninstalls its Action1 agent; with <paramref name="uninstallAgent"/>, the Fleeto agent and watchdog remove themselves when
    /// they next connect, within 30 days. Both requests are written in the same transaction and outlive the endpoint.
    /// </summary>
    public async Task<ServiceResult> DeleteAsync(Caller caller, Guid endpointId, bool removeAction1Agent = false, bool uninstallAgent = false,
        CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.EndpointsDelete) || (removeAction1Agent && !caller.Has(Permissions.Action1AgentRemove)))
        {
            return ServiceResult.Forbidden();
        }

        await using (var scoped = _dbFactory.Create(caller.Scope))
        {
            if (!await scoped.Endpoints.AnyAsync(e => e.Id == endpointId, cancellationToken))
            {
                return ServiceResult.NotFound("endpoint");
            }
        }

        await using var exclusions = await GroupExcludeGuard.EndpointsAsync(_dbFactory, caller, [endpointId], cancellationToken);
        if (exclusions.Problem is { } groupProblem)
        {
            return ServiceResult.Fail(groupProblem);
        }

        var removal = false;
        var deleted = await _revocations.DeleteAsync(endpointId, caller.ToActor(), cancellationToken,
            removeAction1Agent || uninstallAgent
                ? async (db, endpoint, now, token) =>
                {
                    if (removeAction1Agent && await Action1Removal.OperationAsync(db, endpoint, now, token) is { } operation)
                    {
                        Action1Removal.Add(db, caller, endpoint, operation, "Endpoint deleted", now);
                        removal = true;
                    }

                    if (uninstallAgent)
                    {
                        await AgentUninstallRequests.AddAsync(db, caller, [endpoint], now, token);
                    }
                }
                : null);
        if (!deleted)
        {
            return ServiceResult.NotFound("endpoint");
        }

        if (removal)
        {
            await IntegrationFollow.NotifyAsync(_bus, _logger, cancellationToken);
        }

        return ServiceResult.Ok();
    }

    private async Task PublishStatusAsync(Guid endpointId, CancellationToken cancellationToken)
    {
        try
        {
            await _bus.PublishAsync(NotificationChannels.EndpointStatus, endpointId.ToString(), cancellationToken);
        }
        catch (Exception ex)
        {
            // Live updates are a convenience; the change is committed and pages reload it.
            _logger.LogWarning(ex, "Could not publish a status notification for endpoint {EndpointId}", endpointId);
        }
    }

    private IReadOnlyList<T> ParseList<T>(string json, Guid endpointId)
    {
        try
        {
            return JsonSerializer.Deserialize<List<T?>>(json, InventoryJson)?.Where(i => i is not null).Select(i => i!).ToList() ?? [];
        }
        catch (JsonException ex)
        {
            // Agent data is untrusted input: show what can be read, never break the page.
            _logger.LogWarning(ex, "Inventory of endpoint {EndpointId} contains data that could not be read", endpointId);
            return [];
        }
    }
}
