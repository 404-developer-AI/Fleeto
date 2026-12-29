using Fleeto.Core.Domain;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Keeps Action1 in step with the clients and sites of Fleeto while the integration follows them (0.6.0).
/// <list type="bullet">
/// <item>A new client gets an organization and is mapped to it. An unmapped organization with exactly the name Fleeto gives it, with the
/// client code, is taken over; one with only the name or only the code of the client waits for an admin in Settings, Integrations.</item>
/// <item>The organization of every mapped client is named <c>[CODE] Name</c>, see <see cref="Action1Client.OrganizationName"/>.</item>
/// <item>Every site of a mapped client gets an endpoint group whose members are the endpoints of the site Action1 reports.</item>
/// <item>A renamed client or site renames its organization or group; a deleted one removes it.</item>
/// </list>
/// What cannot be read from the current state (a new client, a deletion) is an <see cref="IntegrationOperation"/> that web
/// writes in the same transaction as the change in Fleeto; the rest is compared with what Fleeto last sent. Every call
/// counts against the request budget of the whole instance, so one pass does at most <see cref="MaxWorkPerPass"/> pieces
/// of work and the rest waits for the next one.
/// </summary>
public sealed class IntegrationFollowService : WorkerLoop
{
    /// <summary>Pieces of work (an operation, a rename, a group, the members of a group) in one pass.</summary>
    public const int MaxWorkPerPass = 10;

    /// <summary>The members of a group are compared with Action1 at least this often, even when nothing changed in Fleeto.</summary>
    public static readonly TimeSpan MembersRecheck = TimeSpan.FromHours(24);

    /// <summary>When Action1 refuses an operation, it is tried again after this long; an admin can dismiss it meanwhile.</summary>
    public static readonly TimeSpan RefusedRetry = TimeSpan.FromHours(6);

    /// <summary>After a refusal while comparing state, that part waits this long, so a missing permission does not eat the budget.</summary>
    public static readonly TimeSpan StatePause = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How often the members of the groups are compared with the endpoints of their sites without a notification: it
    /// reads the patch state of every followed endpoint.
    /// </summary>
    public static readonly TimeSpan MembersInterval = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly Action1ClientFactory _clients;
    private readonly CircuitBreaker _breaker;
    private IDisposable? _subscription;
    private DateTime _statePausedUntil = DateTime.MinValue;
    private string? _pauseProblem;

    /// <summary>
    /// What Action1 refused by itself, by mapping, site or group: the name (or members) it refused, and until when it is left alone. In
    /// memory: after a restart of the workers each is tried once more.
    /// </summary>
    private readonly Dictionary<Guid, RefusedItem> _refused = [];

    /// <summary>The items that failed without a refusal, kept past their wait so the next failure waits longer; gone after a success.</summary>
    private readonly Dictionary<Guid, RefusedItem> _failed = [];

    /// <param name="Problem">What Settings shows; null while a failure may still pass by itself.</param>
    /// <param name="Failures">How often in a row it failed without a refusal.</param>
    private sealed record RefusedItem(string Value, DateTime Until, string? Problem, int Failures = 0);

    /// <summary>After this many passing failures in a row, an item is treated as refused: it waits as long and shows in Settings.</summary>
    public const int FailuresUntilRefused = 4;

    private DateTime _membersCheckedAt = DateTime.MinValue;
    private volatile bool _woken;

    public IntegrationFollowService(IFleetoDbContextFactory dbFactory, INotificationBus bus, Action1ClientFactory clients,
        WorkerHeartbeat heartbeat, TimeProvider time, ILogger<IntegrationFollowService> logger)
        : base("integration-follow", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _clients = clients;
        _breaker = new CircuitBreaker(failureThreshold: 3, pause: TimeSpan.FromMinutes(15), time);
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(15);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.Integrations, (_, _) =>
        {
            _woken = true;
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await FollowAsync(cancellationToken);
        return false;
    }

    /// <summary>One pass: operations that are due, then renames, groups and members, within <see cref="MaxWorkPerPass"/>.</summary>
    public async Task FollowAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var integration = await db.Integrations.SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        if (integration is null || !integration.Enabled || !integration.FollowClients || _breaker.IsOpen)
        {
            return;
        }

        using var client = _clients.TryCreate(integration);
        if (client is null)
        {
            return;
        }

        var pass = new Pass(db, integration, client, Time.GetUtcNow().UtcDateTime);
        try
        {
            await RunOperationsAsync(pass, cancellationToken);
            if (pass.Now >= _statePausedUntil)
            {
                _pauseProblem = null;
                await RenameTenantsAsync(pass, cancellationToken);
                await FollowSitesAsync(pass, cancellationToken);
                if (_woken || pass.Now - _membersCheckedAt >= MembersInterval)
                {
                    _woken = false;
                    await FollowMembersAsync(pass, cancellationToken);
                    _membersCheckedAt = pass.Now;
                }
            }
        }
        catch (TransientException)
        {
            // Action1 does not answer; what is done so far is saved below.
        }

        // What is still refused or paused stays in Settings until it is solved, also in the passes that leave it alone.
        pass.Problem ??= _pauseProblem ?? _refused.Values.OrderBy(r => r.Until).FirstOrDefault(r => r.Problem is not null)?.Problem;
        if (pass.Failures.RecordOn(_breaker))
        {
            Logger.LogWarning("Following clients in Action1 failed repeatedly; pausing until {OpenUntil}", _breaker.OpenUntil);
            pass.Problem = "Action1 failed several times in a row, so clients and sites are not followed at the moment. Fleeto tries again by itself every 15 minutes. " +
                           $"The last answer: {pass.LastFailure}";
        }

        if (pass.Problem is null && !pass.Transient)
        {
            integration.FollowMessage = null;
        }
        else if (pass.Problem is not null)
        {
            integration.FollowMessage = Cut(pass.Problem, 1000);
        }

        if (pass.TenantsChanged)
        {
            integration.TenantsJson = JsonSerializer.Serialize(pass.Tenants, Json);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RunOperationsAsync(Pass pass, CancellationToken cancellationToken)
    {
        // The removal of an endpoint (0.6.0) is carried out by PatchRequestService, also when Action1 does not follow the clients.
        var due = await pass.Db.IntegrationOperations
            .Where(o => o.IntegrationId == pass.Integration.Id && o.NextAttemptAt <= pass.Now && o.Kind != IntegrationOperationKind.RemoveEndpoint)
            .OrderBy(o => o.CreatedAt)
            .Take(MaxWorkPerPass)
            .ToListAsync(cancellationToken);

        foreach (var operation in due)
        {
            if (!pass.Spend())
            {
                return;
            }

            var result = operation.Kind switch
            {
                IntegrationOperationKind.CreateTenant => await CreateTenantAsync(pass, operation, cancellationToken),
                IntegrationOperationKind.DeleteTenant => await DeleteTenantAsync(pass, operation, cancellationToken),
                IntegrationOperationKind.MoveEndpoint => await MoveEndpointAsync(pass, operation, cancellationToken),
                _ => await DeleteGroupAsync(pass, operation, cancellationToken)
            };

            if (result is null)
            {
                continue; // done and removed, or put back to wait with its cause
            }

            operation.Attempts++;
            operation.LastError = Cut(result.Message, 1000);
            if (result.Permanent || result.ItemRefused)
            {
                operation.NextAttemptAt = pass.Now + RefusedRetry;
                Logger.LogWarning("Action1 refused {Kind} for {Name}: {Message}", operation.Kind, operation.Name, result.Message);
            }
            else
            {
                operation.NextAttemptAt = pass.Now + TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(operation.Attempts, 6))));
                pass.Transient = true;
                if (pass.Failures.Stop)
                {
                    throw new TransientException();
                }
            }
        }
    }

    /// <summary>
    /// Creates an organization for a new client and maps it, or maps the unmapped one that has exactly the name Fleeto gives it. Returns null
    /// when the operation is done (and removes it) or waits for an admin, else the failure.
    /// </summary>
    private async Task<IntegrationResult?> CreateTenantAsync(Pass pass, IntegrationOperation operation, CancellationToken cancellationToken)
    {
        var db = pass.Db;
        var target = operation.TargetClientId is { } clientId
            ? await db.Clients.AsNoTracking().SingleOrDefaultAsync(c => c.Id == clientId, cancellationToken)
            : null;
        var mappings = await db.IntegrationMappings.Where(m => m.IntegrationId == pass.Integration.Id).ToListAsync(cancellationToken);
        if (target is null || mappings.Any(m => m.ClientId == target.Id))
        {
            // The client is gone, or an admin mapped it meanwhile: nothing left to do.
            db.IntegrationOperations.Remove(operation);
            return null;
        }

        var tenants = await pass.ReadTenantsAsync(cancellationToken);
        if (!tenants.Ok)
        {
            return tenants;
        }

        // Fleeto takes an organization over by itself only when it has the whole name it would give it, "[ACME] Acme Corporation": one it made
        // before, or one an admin named for this client. The endpoints in an organization come under the client with it, so the name or the code
        // alone, which a former client can have had as well, is a question for an admin (0.9.1).
        var mapped = mappings.Select(m => m.ExternalTenantId).ToHashSet(StringComparer.Ordinal);
        var wanted = Action1Client.OrganizationName(target.Code, target.Name);
        // An organization that carries the name of another client is left alone, whoever that client is: mapping it is a decision of somebody
        // who may manage the integration, never of who creates a client.
        var others = await db.Clients.AsNoTracking().Where(c => c.Id != target.Id).Select(c => new { c.Code, c.Name }).ToListAsync(cancellationToken);
        var unmapped = pass.Tenants.Where(t => !mapped.Contains(t.Id) && !others.Any(o => BelongsTo(t.Name, o.Code, o.Name))).ToList();
        var existing = unmapped.FirstOrDefault(t => SameName(t.Name, wanted));
        if (existing is null && operation.ConfirmedAt is null && unmapped.FirstOrDefault(t => BelongsTo(t.Name, target.Code, target.Name)) is { } proposed)
        {
            operation.ExternalTenantId = proposed.Id;
            operation.LastError = Cut(
                $"Action1 already has an organization {proposed.Name} that is mapped to no client. Fleeto does not map it by itself, because its endpoints would " +
                "come under this client. Map it, or let Fleeto create a new organization.", 1000);
            operation.NextAttemptAt = pass.Now + RefusedRetry;
            Logger.LogWarning("Client {Code} is not mapped: Action1 organization {Tenant} has its name and waits for an admin", target.Code, proposed.Id);
            return null;
        }

        if (existing is null && pass.TenantsPartial)
        {
            return IntegrationResult.Fail("Action1 listed organizations Fleeto could not read, so it cannot tell whether this client already has one. " +
                "Fleeto tries again; map the client in Settings, Integrations when this stays.");
        }

        string tenantId;
        string tenantName;
        bool created;
        if (existing is not null)
        {
            (tenantId, tenantName, created) = (existing.Id, existing.Name, false);
        }
        else
        {
            tenantName = wanted;
            var result = pass.Seen(await pass.Client.CreateOrganizationAsync(tenantName, $"Created by Fleeto for client {target.Code}.", cancellationToken));
            if (!result.Ok)
            {
                return result;
            }

            (tenantId, created) = (result.Value!, true);
            pass.Tenants.Add(new ExternalTenant(tenantId, tenantName));
            pass.TenantsChanged = true;
        }

        db.IntegrationMappings.Add(new IntegrationMapping
        {
            Id = Guid.NewGuid(),
            IntegrationId = pass.Integration.Id,
            ClientId = target.Id,
            ExternalTenantId = tenantId,
            ExternalTenantName = tenantName,
            SyncedName = tenantName,
            CreatedAt = pass.Now
        });
        db.IntegrationOperations.Remove(operation);
        Audit(db, created ? AuditActions.IntegrationTenantCreated : AuditActions.IntegrationMappingChanged, pass, target.Id,
            new { Type = IntegrationType.Action1.ToString(), target.Code, TenantId = tenantId, TenantName = tenantName, Change = created ? "created" : "mapped by name and code" });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // The client was deleted or mapped in the same moment. An organization made for nobody is removed again.
            Logger.LogWarning(ex, "The Action1 organization for client {Code} could not be mapped", target.Code);
            db.ChangeTracker.Clear();
            if (created)
            {
                db.IntegrationOperations.Add(NewOperation(pass, IntegrationOperationKind.DeleteTenant, null, tenantId, string.Empty, tenantName));
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }

        Logger.LogInformation("Client {Code} is mapped to Action1 organization {Tenant} ({Change})", target.Code, tenantId,
            created ? "created" : "existing");
        return null;
    }

    private async Task<IntegrationResult?> DeleteTenantAsync(Pass pass, IntegrationOperation operation, CancellationToken cancellationToken)
    {
        var db = pass.Db;
        if (await db.IntegrationMappings.AnyAsync(m => m.IntegrationId == pass.Integration.Id && m.ExternalTenantId == operation.ExternalTenantId,
                cancellationToken))
        {
            // Mapped to another client since: that client uses it, so it stays.
            db.IntegrationOperations.Remove(operation);
            return null;
        }

        var result = pass.Seen(await pass.Client.DeleteOrganizationAsync(operation.ExternalTenantId, cancellationToken));
        if (!result.Ok)
        {
            return result.Permanent
                ? IntegrationResult.Fail(
                    $"{result.Message} Action1 removes an organization only when it holds no endpoints and is not the last organization. " +
                    "Remove its endpoints in the Action1 console, or dismiss this here; Fleeto tries again every 6 hours.", permanent: true)
                : result;
        }

        db.IntegrationOperations.Remove(operation);
        pass.RemoveTenant(operation.ExternalTenantId);

        Audit(db, AuditActions.IntegrationTenantDeleted, pass, null,
            new { Type = IntegrationType.Action1.ToString(), TenantId = operation.ExternalTenantId, TenantName = operation.Name });
        Logger.LogInformation("Action1 organization {Tenant} of a deleted client was removed", operation.ExternalTenantId);
        return null;
    }

    private async Task<IntegrationResult?> DeleteGroupAsync(Pass pass, IntegrationOperation operation, CancellationToken cancellationToken)
    {
        var db = pass.Db;
        if (await db.IntegrationSiteGroups.AnyAsync(g => g.ExternalGroupId == operation.ExternalGroupId, cancellationToken))
        {
            db.IntegrationOperations.Remove(operation);
            return null;
        }

        var result = pass.Seen(await pass.Client.DeleteGroupAsync(operation.ExternalTenantId, operation.ExternalGroupId, cancellationToken));
        if (!result.Ok)
        {
            return result;
        }

        db.IntegrationOperations.Remove(operation);
        return null;
    }

    /// <summary>
    /// Moves an endpoint into the organization of the client it belongs to in Fleeto. The target is read again here, so a
    /// mapping changed since the patch sync saw it decides; afterwards the patch state is read again at once, so the
    /// endpoint shows its state under its new client instead of "not covered" for up to four hours. Who claims the Action1
    /// id is judged again by <see cref="Action1Claims"/> first, so a move no admin confirmed never reaches Action1.
    /// </summary>
    private async Task<IntegrationResult?> MoveEndpointAsync(Pass pass, IntegrationOperation operation, CancellationToken cancellationToken)
    {
        var db = pass.Db;
        var target = operation.TargetClientId is { } clientId
            ? await db.IntegrationMappings.AsNoTracking()
                .Where(m => m.IntegrationId == pass.Integration.Id && m.ClientId == clientId)
                .Select(m => new { m.ExternalTenantId, m.ExternalTenantName, m.ClientId })
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        if (target is null || target.ExternalTenantId == operation.ExternalTenantId)
        {
            db.IntegrationOperations.Remove(operation);
            return null;
        }

        // The Action1 id is the word of an agent, so who claims it is judged again now, as the patch sync judged it: a move
        // that no longer goes to this client is dropped (the next sync queues the right one), and one that no admin confirmed for the
        // endpoint that claims it now waits.
        var key = operation.ExternalEndpointId.ToLowerInvariant();
        var claims = await Action1Claims.ReadAsync(db, [key], cancellationToken);
        var tenantOfClient = await db.IntegrationMappings.AsNoTracking()
            .Where(m => m.IntegrationId == pass.Integration.Id)
            .ToDictionaryAsync(m => m.ClientId, m => m.ExternalTenantId, cancellationToken);
        var move = Action1Claims.Decide(claims[key], operation.ExternalTenantId, tenantOfClient);
        if (move is null || move.Owner.ClientId != target.ClientId)
        {
            db.IntegrationOperations.Remove(operation);
            return null;
        }

        if (!move.IsConfirmed(operation))
        {
            operation.ClaimedByEndpointId = move.CanConfirm ? move.Owner.EndpointId : null;
            (operation.ConfirmedAt, operation.ConfirmedByUserId, operation.ConfirmedByName) = (null, null, null);
            operation.Name = Cut(move.Owner.Hostname, 200);
            operation.LastError = Cut(move.Reason, 1000);
            operation.NextAttemptAt = pass.Now + RefusedRetry;
            Logger.LogWarning("Action1 endpoint {Endpoint} is not moved: it waits for an admin", operation.ExternalEndpointId);
            return null;
        }

        var result = pass.Seen(await pass.Client.MoveEndpointAsync(operation.ExternalTenantId, operation.ExternalEndpointId, target.ExternalTenantId,
            cancellationToken));
        if (!result.Ok)
        {
            return result;
        }

        db.IntegrationOperations.Remove(operation);
        pass.Integration.PatchSyncedAt = null;
        Audit(db, AuditActions.IntegrationEndpointMoved, pass, target.ClientId, new
        {
            Type = IntegrationType.Action1.ToString(),
            Hostname = operation.Name,
            EndpointId = operation.ExternalEndpointId,
            FromTenantId = operation.ExternalTenantId,
            ToTenantId = target.ExternalTenantId,
            ToTenantName = target.ExternalTenantName,
            ConfirmedBy = operation.ConfirmedByName
        });
        Logger.LogInformation("Action1 endpoint {Endpoint} moved from organization {From} to {To}", operation.ExternalEndpointId,
            operation.ExternalTenantId, target.ExternalTenantId);
        return null;
    }

    /// <summary>
    /// Gives the organization of every mapped client the name <see cref="Action1Client.OrganizationName"/> makes of it,
    /// when that differs from the name Fleeto last brought it in step with. The name is made here rather than in the
    /// query, so it is cut the same way as when it is stored; one row per mapped client.
    /// </summary>
    private async Task RenameTenantsAsync(Pass pass, CancellationToken cancellationToken)
    {
        var db = pass.Db;
        var mapped = await (from m in db.IntegrationMappings
                            join c in db.Clients on m.ClientId equals c.Id
                            where m.IntegrationId == pass.Integration.Id
                            select new { Mapping = m, c.Code, c.Name })
            .ToListAsync(cancellationToken);
        var renamed = mapped.Select(item => new { item.Mapping, Name = Action1Client.OrganizationName(item.Code, item.Name) })
            .Where(item => NeedsWork(item.Mapping.Id, item.Mapping.SyncedName, item.Name, pass.Now))
            .Take(MaxWorkPerPass)
            .ToList();

        foreach (var item in renamed)
        {
            if (!pass.Spend())
            {
                return;
            }

            var result = pass.Seen(await pass.Client.RenameOrganizationAsync(item.Mapping.ExternalTenantId, item.Name, cancellationToken));
            if (!result.Ok)
            {
                if (Refused(pass, result, $"Fleeto could not rename Action1 organization {item.Mapping.ExternalTenantName}.", item.Mapping.Id, item.Name))
                {
                    continue;
                }

                return;
            }

            _failed.Remove(item.Mapping.Id);
            item.Mapping.SyncedName = item.Name;
            item.Mapping.ExternalTenantName = item.Name;
            pass.RenameTenant(item.Mapping.ExternalTenantId, item.Name);
        }
    }

    /// <summary>
    /// Gives every site of a mapped client its endpoint group and keeps the names equal. A group of a client that is no
    /// longer mapped, or mapped to another organization, is let go: Fleeto stops following it and leaves it in Action1.
    /// </summary>
    private async Task FollowSitesAsync(Pass pass, CancellationToken cancellationToken)
    {
        var db = pass.Db;
        var mappings = await db.IntegrationMappings.AsNoTracking().Where(m => m.IntegrationId == pass.Integration.Id)
            .ToDictionaryAsync(m => m.ClientId, cancellationToken);
        var groups = await db.IntegrationSiteGroups.Where(g => g.IntegrationId == pass.Integration.Id).ToListAsync(cancellationToken);
        foreach (var group in groups.Where(g => !mappings.TryGetValue(g.ClientId, out var m) || m.ExternalTenantId != g.ExternalTenantId).ToList())
        {
            db.IntegrationSiteGroups.Remove(group);
            groups.Remove(group);
        }

        var clientIds = mappings.Keys.ToList();
        var sites = await db.Sites.AsNoTracking().Where(s => clientIds.Contains(s.ClientId))
            .OrderBy(s => s.CreatedAt)
            .Select(s => new { s.Id, s.ClientId, s.Name, ClientCode = s.Client!.Code })
            .ToListAsync(cancellationToken);
        var existing = mappings.Values.Select(m => m.Id).Concat(sites.Select(s => s.Id)).Concat(groups.Select(g => g.Id)).ToHashSet();
        foreach (var gone in _refused.Keys.Concat(_failed.Keys).Where(id => !existing.Contains(id)).ToList())
        {
            _refused.Remove(gone);
            _failed.Remove(gone);
        }

        var bySite = groups.ToDictionary(g => g.SiteId);
        var existingGroups = new Dictionary<string, List<ExternalTenant>>(StringComparer.Ordinal);
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        var partial = new HashSet<string>(StringComparer.Ordinal);

        foreach (var site in sites)
        {
            var tenantId = mappings[site.ClientId].ExternalTenantId;
            var group = bySite.GetValueOrDefault(site.Id);
            if (!NeedsWork(site.Id, group?.SyncedName, site.Name, pass.Now))
            {
                continue;
            }

            if (group is not null)
            {
                if (!pass.Spend())
                {
                    return;
                }

                var renamed = pass.Seen(await pass.Client.RenameGroupAsync(tenantId, group.ExternalGroupId, site.Name, cancellationToken));
                if (!renamed.Ok)
                {
                    if (Refused(pass, renamed, $"Fleeto could not rename the Action1 endpoint group of site {site.Name}.", site.Id, site.Name))
                    {
                        continue;
                    }

                    return;
                }

                _failed.Remove(site.Id);
                group.SyncedName = site.Name;
                continue;
            }

            if (unreadable.Contains(tenantId))
            {
                continue;
            }

            if (!pass.Spend())
            {
                return;
            }

            // A group with the site's name that no site follows is taken over, so a pass that failed halfway never
            // leaves a second group behind.
            if (!existingGroups.TryGetValue(tenantId, out var known))
            {
                var listed = pass.Seen(await pass.Client.ListGroupsAsync(tenantId, cancellationToken));
                if (!listed.Ok)
                {
                    if (Refused(pass, listed, $"Fleeto could not read the endpoint groups of Action1 organization {mappings[site.ClientId].ExternalTenantName}.",
                            site.Id, site.Name))
                    {
                        // Its other sites would ask the same question again.
                        unreadable.Add(tenantId);
                        continue;
                    }

                    return;
                }

                if (listed.Partial)
                {
                    // The group of a site may be the one that could not be read, and creating it again would leave two.
                    partial.Add(tenantId);
                }

                known = [.. listed.Value!];
                existingGroups[tenantId] = known;
            }

            var followed = groups.Select(g => g.ExternalGroupId).ToHashSet(StringComparer.Ordinal);
            var groupId = known.FirstOrDefault(g => !followed.Contains(g.Id) && SameName(g.Name, site.Name))?.Id;
            if (groupId is null && partial.Contains(tenantId))
            {
                Refused(pass, IntegrationResult.Fail("Action1 listed endpoint groups Fleeto could not read.") with { ItemRefused = true },
                    $"Fleeto cannot tell whether the Action1 endpoint group of site {site.Name} exists, so it does not create it.", site.Id, site.Name);
                continue;
            }

            if (groupId is null)
            {
                var created = pass.Seen(await pass.Client.CreateGroupAsync(tenantId, site.Name,
                    $"Site {site.Name} of client {site.ClientCode} in Fleeto. Fleeto keeps its members equal to the endpoints of the site.",
                    cancellationToken));
                if (!created.Ok)
                {
                    if (Refused(pass, created, $"Fleeto could not create the Action1 endpoint group of site {site.Name}.", site.Id, site.Name))
                    {
                        continue;
                    }

                    return;
                }

                groupId = created.Value!;
                known.Add(new ExternalTenant(groupId, site.Name));
            }

            _failed.Remove(site.Id);
            var row = new IntegrationSiteGroup
            {
                Id = Guid.NewGuid(),
                IntegrationId = pass.Integration.Id,
                ClientId = site.ClientId,
                SiteId = site.Id,
                ExternalTenantId = tenantId,
                ExternalGroupId = groupId,
                SyncedName = site.Name,
                CreatedAt = pass.Now
            };
            db.IntegrationSiteGroups.Add(row);
            groups.Add(row);
        }
    }

    /// <summary>
    /// Makes the members of every group the endpoints of its site that Action1 reports in that organization. Only what
    /// changed in Fleeto is compared, and every group at least once a day, so a member removed in Action1 comes back.
    /// </summary>
    private async Task FollowMembersAsync(Pass pass, CancellationToken cancellationToken)
    {
        var db = pass.Db;
        await db.SaveChangesAsync(cancellationToken); // groups created above take part in this pass
        var groups = await db.IntegrationSiteGroups.Where(g => g.IntegrationId == pass.Integration.Id).ToListAsync(cancellationToken);
        if (groups.Count == 0)
        {
            return;
        }

        var siteIds = groups.Select(g => g.SiteId).ToList();
        var members = await (from p in db.EndpointPatchStates
                             join e in db.Endpoints on p.EndpointId equals e.Id
                             where siteIds.Contains(e.SiteId) && p.ExternalEndpointId != ""
                             select new { e.SiteId, p.ExternalTenantId, p.ExternalEndpointId })
            .ToListAsync(cancellationToken);

        foreach (var group in groups.OrderBy(g => g.MembersSyncedAt ?? DateTime.MinValue))
        {
            var wanted = members.Where(m => m.SiteId == group.SiteId && m.ExternalTenantId == group.ExternalTenantId)
                .Select(m => m.ExternalEndpointId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var hash = Hash(wanted);
            if ((hash == group.MembersHash && group.MembersSyncedAt is { } synced && pass.Now - synced < MembersRecheck) || LeftAlone(group.Id, hash, pass.Now))
            {
                continue;
            }

            _refused.Remove(group.Id);

            if (!pass.Spend())
            {
                return;
            }

            var current = pass.Seen(await pass.Client.ListGroupMembersAsync(group.ExternalTenantId, group.ExternalGroupId, cancellationToken));
            if (!current.Ok)
            {
                if (Refused(pass, current, $"Fleeto could not read the members of the Action1 endpoint group {group.SyncedName}.", group.Id, hash))
                {
                    continue;
                }

                return;
            }

            if (current.Value is null)
            {
                // Removed in Action1: the next pass creates it again.
                db.IntegrationSiteGroups.Remove(group);
                continue;
            }

            var present = current.Value.Select(m => m.EndpointId).ToHashSet(StringComparer.Ordinal);
            var add = wanted.Where(id => !present.Contains(id)).ToList();
            var wantedSet = wanted.ToHashSet(StringComparer.Ordinal);
            var remove = current.Value.Where(m => m.Manual && !wantedSet.Contains(m.EndpointId)).Select(m => m.EndpointId).ToList();
            if (add.Count > 0 || remove.Count > 0)
            {
                var changed = pass.Seen(await pass.Client.ChangeGroupMembersAsync(group.ExternalTenantId, group.ExternalGroupId, add, remove, cancellationToken));
                if (!changed.Ok)
                {
                    if (Refused(pass, changed, $"Fleeto could not change the members of the Action1 endpoint group {group.SyncedName}.", group.Id, hash))
                    {
                        continue;
                    }

                    return;
                }
            }

            _failed.Remove(group.Id);
            group.MembersHash = hash;
            group.MembersSyncedAt = pass.Now;
        }
    }

    /// <summary>
    /// Records a failure while comparing state, and gives true when the pass goes on with the other items. A refusal of this one item leaves
    /// only that item alone, until it changes or <see cref="RefusedRetry"/> passed. A failure that may pass does the same for minutes, longer
    /// each time, and after <see cref="FailuresUntilRefused"/> times it counts as a refusal (0.9.1): an item Action1 fails on every time must
    /// not keep the others from being followed. A missing permission is shown in Settings and pauses this part for every client; an Action1
    /// that does not answer ends the pass.
    /// </summary>
    private bool Refused(Pass pass, IntegrationResult result, string what, Guid itemId, string value)
    {
        if (result.Permanent && !result.ItemRefused)
        {
            _pauseProblem = pass.Problem = $"{what} {result.Message} Check that the role of the API credentials may manage organizations and endpoints.";
            _statePausedUntil = pass.Now + StatePause;
            Logger.LogWarning("{What} {Message}", what, result.Message);
            return false;
        }

        Logger.LogWarning("{What} {Message}", what, result.Message);
        var failures = result.ItemRefused ? 0 : (_failed.TryGetValue(itemId, out var before) && before.Value == value ? before.Failures : 0) + 1;
        if (result.ItemRefused || failures >= FailuresUntilRefused)
        {
            _failed.Remove(itemId);
            _refused[itemId] = new RefusedItem(value, pass.Now + RefusedRetry,
                $"{what} {result.Message} The others are followed as usual. Change the name in Fleeto, or check it in the Action1 console; it is tried again after 6 hours.");
            return true;
        }

        pass.Transient = true;
        _refused[itemId] = _failed[itemId] = new RefusedItem(value, pass.Now + TimeSpan.FromMinutes(Math.Pow(2, failures)), null, failures);
        return pass.Failures.Stop ? throw new TransientException() : true;
    }

    /// <summary>True while Action1 refused exactly this value for the item less than <see cref="RefusedRetry"/> ago.</summary>
    private bool LeftAlone(Guid itemId, string value, DateTime now) =>
        _refused.TryGetValue(itemId, out var refused) && refused.Value == value && now < refused.Until;

    /// <summary>True when a name has to be sent to Action1: it differs from the last one that was, and was not refused.</summary>
    private bool NeedsWork(Guid itemId, string? synced, string name, DateTime now)
    {
        if (synced != name && LeftAlone(itemId, name, now))
        {
            return false;
        }

        _refused.Remove(itemId);
        return synced != name;
    }

    private IntegrationOperation NewOperation(Pass pass, IntegrationOperationKind kind, Guid? clientId, string tenantId, string groupId,
        string name) => new()
    {
        Id = Guid.NewGuid(),
        IntegrationId = pass.Integration.Id,
        Kind = kind,
        TargetClientId = clientId,
        ExternalTenantId = tenantId,
        ExternalGroupId = groupId,
        Name = Cut(name, 200),
        NextAttemptAt = pass.Now,
        CreatedAt = pass.Now
    };

    private static void Audit(FleetoDbContext db, string action, Pass pass, Guid? clientId, object details) =>
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(action, "Integration", pass.Integration.Id.ToString(), clientId,
            AuditActorType.System, "fleeto-workers", "fleeto-workers", details), pass.Now));

    /// <summary>True when the name of an organization is that of this client, or starts with its client code as Fleeto writes it.</summary>
    private static bool BelongsTo(string organization, string code, string name) =>
        SameName(organization, name) || SameName(organization, Action1Client.OrganizationName(code, name)) ||
        organization.TrimStart().StartsWith($"[{code}]", StringComparison.OrdinalIgnoreCase);

    private static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static string Hash(IEnumerable<string> ids) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', ids))));

    private static string Cut(string value, int max) => SafeText.Cut(value, max);

    private sealed class TransientException : Exception;

    /// <summary>What one pass knows and has spent.</summary>
    private sealed class Pass(FleetoDbContext db, Integration integration, Action1Client client, DateTime now)
    {
        private int _work;

        public FleetoDbContext Db { get; } = db;
        public Integration Integration { get; } = integration;
        public Action1Client Client { get; } = client;
        public DateTime Now { get; } = now;
        public string? Problem { get; set; }
        public bool Transient { get; set; }
        public bool TenantsChanged { get; set; }
        public bool TenantsLoaded { get; private set; }

        /// <summary>Organizations were left out of the list, so one that is not in it may exist.</summary>
        public bool TenantsPartial { get; private set; }

        public List<ExternalTenant> Tenants { get; private set; } = ReadStored(integration);

        public PassFailures Failures { get; } = new();

        /// <summary>What Action1 said about the last call that failed in a way that may pass.</summary>
        public string? LastFailure { get; private set; }

        /// <summary>Counts the outcome of one call, so one item that fails is told apart from a product that is down.</summary>
        public T Seen<T>(T result) where T : IntegrationResult
        {
            Failures.Record(result.Ok, result.Permanent || result.ItemRefused);
            if (result is { Ok: false, Permanent: false, ItemRefused: false })
            {
                LastFailure = result.Message;
            }

            return result;
        }

        public bool Spend() => ++_work <= MaxWorkPerPass;

        /// <summary>Reads the organizations once per pass, so a new client is matched against what Action1 has now.</summary>
        public async Task<IntegrationResult> ReadTenantsAsync(CancellationToken cancellationToken)
        {
            if (TenantsLoaded)
            {
                return IntegrationResult.Success();
            }

            var result = Seen(await Client.ListTenantsAsync(cancellationToken));
            if (!result.Ok)
            {
                return result;
            }

            Tenants = ExternalTenants.Clean(result.Value!);
            TenantsLoaded = true;
            TenantsPartial = result.Partial;
            TenantsChanged = true;
            Integration.TenantsUpdatedAt = Now;
            return IntegrationResult.Success();
        }

        public void RemoveTenant(string id)
        {
            Tenants.RemoveAll(t => t.Id == id);
            TenantsChanged = true;
        }

        public void RenameTenant(string id, string name)
        {
            var index = Tenants.FindIndex(t => t.Id == id);
            if (index >= 0)
            {
                Tenants[index] = Tenants[index] with { Name = name };
                TenantsChanged = true;
            }
        }

        private static List<ExternalTenant> ReadStored(Integration integration)
        {
            try
            {
                return JsonSerializer.Deserialize<List<ExternalTenant>>(integration.TenantsJson, Json) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }
}
