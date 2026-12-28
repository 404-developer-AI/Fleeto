using System.Text.Json;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

/// <summary>One client mapped to a tenant of the integration, for the mapping list.</summary>
/// <param name="AgentInstallerUrl">
/// Where the Action1 agent installer of this organization is downloaded (0.4.0 step 3). Read from Action1 when it hands
/// it out, otherwise pasted from the Action1 console. Empty means Fleeto cannot install that agent for this client.
/// </param>
public sealed record IntegrationMappingView(Guid Id, Guid ClientId, string ClientCode, string ClientName, string TenantId, string TenantName,
    string AgentInstallerUrl);

/// <summary>
/// A change Action1 still has to make because the integration follows clients and sites (0.6.0), for Settings.
/// </summary>
/// <param name="LastError">Why the last attempt failed, or what an admin has to know to confirm a move; null while it has not been tried.</param>
/// <param name="ConfirmFor">The endpoint a move to another client waits for an admin for; null when there is nothing to confirm.</param>
/// <param name="FromClient">The client a move leaves, by its code and name; null when its organization is not mapped.</param>
/// <param name="ToClient">The client a move goes to.</param>
/// <param name="Confirmed">An admin confirmed the move and Action1 still has to make it.</param>
public sealed record IntegrationOperationView(Guid Id, IntegrationOperationKind Kind, string Name, int Attempts, string? LastError,
    DateTime NextAttemptAt, DateTime CreatedAt, Guid? ConfirmFor = null, string? FromClient = null, string? ToClient = null, bool Confirmed = false);

/// <summary>A client of this instance, for the mapping choice.</summary>
public sealed record IntegrationClient(Guid Id, string Code, string Name);

/// <summary>
/// What Settings shows about the Action1 integration. The credentials themselves are never part of it: only which client
/// id is in use and whether a secret is stored.
/// </summary>
/// <param name="TestPending">True while the workers still have to run the connection test an admin asked for.</param>
/// <param name="Tenants">The organizations as the workers last read them, for the mapping choice.</param>
/// <param name="FollowClients">Action1 follows the clients and sites of Fleeto (0.6.0).</param>
/// <param name="FollowMessage">Why following them last failed, with the next step; null when it works.</param>
/// <param name="Operations">What Action1 still has to do for clients and sites that were created or deleted.</param>
public sealed record IntegrationView(Guid Id, IntegrationType Type, bool Enabled, Action1Region Region, string CredentialName,
    IntegrationStatus Status, string? StatusMessage, DateTime? LastAttemptAt, DateTime? LastSuccessAt,
    IReadOnlyList<IntegrationMappingView> Mappings, DateTime UpdatedAt, bool TestPending,
    IReadOnlyList<ExternalTenant> Tenants, DateTime? TenantsUpdatedAt, bool FollowClients = false, string? FollowMessage = null,
    IReadOnlyList<IntegrationOperationView>? Operations = null);

/// <param name="ClientSecret">Blank when editing keeps the stored secret.</param>
/// <param name="FollowClients">Action1 follows the clients and sites of Fleeto (0.6.0).</param>
public sealed record Action1Input(string? ClientId, string? ClientSecret, Action1Region Region, bool Enabled, bool FollowClients = false);

/// <summary>
/// The Action1 integration for admins (0.4.0): one enterprise per instance, its credentials write-only (stored encrypted
/// and bound to the row, never returned), a connection test, and the mapping of Action1 organizations to clients. An
/// organization maps to exactly one client and a client to at most one organization, so patch state can never land under
/// another client.
/// </summary>
public sealed class IntegrationService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly INotificationBus _bus;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;

    /// <summary>
    /// The Action1 account and the organization of a client decide which agent Fleeto installs on endpoints, and who manages them through it.
    /// </summary>
    public const string AccountProblem =
        "Only an admin can change the Action1 account or the organization of a client, because they decide who can manage the endpoints. Ask an admin.";

    public IntegrationService(IFleetoDbContextFactory dbFactory, ISecretProtector protector, INotificationBus bus, IServiceScopeFactory scopeFactory,
        TimeProvider time)
    {
        _scopeFactory = scopeFactory;
        _dbFactory = dbFactory;
        _protector = protector;
        _bus = bus;
        _time = time;
    }

    /// <summary>The Action1 integration, or null while none is configured.</summary>
    public async Task<IntegrationView?> GetAction1Async(Caller caller, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.IntegrationsManage);
        await using var db = _dbFactory.CreateSystem();
        var integration = await db.Integrations.AsNoTracking().Include(i => i.Mappings)
            .SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        if (integration is null)
        {
            return null;
        }

        var clientIds = integration.Mappings.Select(m => m.ClientId).ToList();
        var clients = await db.Clients.AsNoTracking().Where(c => clientIds.Contains(c.Id))
            .Select(c => new IntegrationClient(c.Id, c.Code, c.Name)).ToDictionaryAsync(c => c.Id, cancellationToken);
        string? ClientOf(Guid? id) => id is { } clientId && clients.TryGetValue(clientId, out var client) ? $"{client.Code} · {client.Name}" : null;
        var clientOfTenant = integration.Mappings.GroupBy(m => m.ExternalTenantId).ToDictionary(g => g.Key, g => g.First().ClientId);
        var operations = (await db.IntegrationOperations.AsNoTracking().Where(o => o.IntegrationId == integration.Id)
                .OrderBy(o => o.CreatedAt).Take(200)
                .ToListAsync(cancellationToken))
            .Select(o =>
            {
                var move = o.Kind == IntegrationOperationKind.MoveEndpoint;
                return new IntegrationOperationView(o.Id, o.Kind, o.Name, o.Attempts, o.LastError, o.NextAttemptAt, o.CreatedAt,
                    move && o.ConfirmedAt is null ? o.ClaimedByEndpointId : null,
                    move && clientOfTenant.TryGetValue(o.ExternalTenantId, out var from) ? ClientOf(from) : null,
                    move ? ClientOf(o.TargetClientId) : null,
                    move && o.ConfirmedAt is not null);
            })
            .ToList();

        return ToView(integration, clients) with { Operations = operations };
    }

    /// <summary>Every client of the instance, for the mapping choice.</summary>
    public async Task<IReadOnlyList<IntegrationClient>> ListClientsAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.IntegrationsManage);
        await using var db = _dbFactory.CreateSystem();
        return await db.Clients.AsNoTracking().OrderBy(c => c.Code)
            .Select(c => new IntegrationClient(c.Id, c.Code, c.Name)).ToListAsync(cancellationToken);
    }

    /// <summary>An admin with a fresh authenticator code, for a change of the Action1 account or an organization; null when it is one.</summary>
    private async Task<string?> AccountProblemAsync(Caller caller, string? code, string action) =>
        !caller.IsAdmin ? AccountProblem : await FreshTotp.VerifyAsync(_scopeFactory, caller, code, action, _time.GetUtcNow());

    /// <summary>
    /// Stores the Action1 credentials. A blank secret keeps the one that is stored. Another account or region needs an admin and
    /// <paramref name="code"/>; the switches need the permission only.
    /// </summary>
    public async Task<ServiceResult> SaveAction1Async(Caller caller, Action1Input input, string? code = null, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.IntegrationsManage))
        {
            return ServiceResult.Forbidden();
        }

        var clientId = (input.ClientId ?? string.Empty).Trim();
        if (clientId.Length is 0 or > 200)
        {
            return ServiceResult.Fail("Enter the Action1 client id of the API credentials. It is shown in the Action1 console under Configuration, Users & API Credentials.");
        }

        await using var db = _dbFactory.CreateSystem();
        var now = _time.GetUtcNow().UtcDateTime;
        var integration = await db.Integrations.Include(i => i.Mappings)
            .SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        var creating = integration is null;
        if (integration is null)
        {
            integration = new Integration { Id = Guid.NewGuid(), Type = IntegrationType.Action1, CreatedAt = now };
            db.Integrations.Add(integration);
        }

        var secret = (input.ClientSecret ?? string.Empty).Trim();
        var secretChanged = secret.Length > 0;
        if (secret.Length == 0)
        {
            if (creating || string.IsNullOrEmpty(integration.EncryptedCredentials))
            {
                return ServiceResult.Fail("Enter the Action1 client secret. It is shown once when the API credentials are created in the Action1 console.");
            }

            // Keep the stored secret, but let the client id and the region change.
            secret = IntegrationCredentials.Unprotect(_protector, integration.Id, integration.EncryptedCredentials).ClientSecret;
        }
        else if (secret.Length > 500)
        {
            return ServiceResult.Fail("That client secret is longer than Action1 issues. Copy it again from the Action1 console.");
        }

        // An instance that patches with Fleeto (0.9.0) keeps Action1 only to remove its agents: it does not follow clients and sites.
        if (input.FollowClients && !integration.FollowClients && await PatchManagers.GetAsync(db, cancellationToken) == PatchManager.Fleeto)
        {
            return ServiceResult.Fail("This instance patches with Fleeto, so Action1 does not follow its clients and sites. An admin can choose Action1 in Settings, Instance.");
        }

        var regionChanged = integration.Region != input.Region;
        if ((creating || secretChanged || regionChanged || integration.CredentialName != clientId) &&
            await AccountProblemAsync(caller, code, "Changing the Action1 account") is { } accountProblem)
        {
            return ServiceResult.Fail(accountProblem);
        }

        var followChanged = integration.FollowClients != input.FollowClients;
        integration.FollowClients = input.FollowClients;
        if (!input.FollowClients)
        {
            integration.FollowMessage = null;
        }

        integration.Region = input.Region;
        integration.CredentialName = clientId;
        integration.EncryptedCredentials = IntegrationCredentials.Protect(_protector, integration.Id, new Action1Credentials(clientId, secret));
        integration.Enabled = input.Enabled;
        integration.UpdatedAt = now;
        if (secretChanged || regionChanged || creating)
        {
            // The connection has to prove itself again before anything says it works.
            integration.Status = IntegrationStatus.Unknown;
            integration.StatusMessage = null;
        }

        if (integration.Enabled)
        {
            // New or changed credentials prove themselves right away: the workers pick this up within a minute.
            integration.SyncRequestedAt = now;
        }

        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(secretChanged ? AuditActions.CredentialChanged : AuditActions.IntegrationChanged,
            "Integration", integration.Id.ToString(), null, new
            {
                Change = creating ? "created" : "updated",
                Type = IntegrationType.Action1.ToString(),
                Region = input.Region.ToString(),
                CredentialName = clientId,
                SecretChanged = secretChanged,
                integration.Enabled,
                integration.FollowClients
            }), now));
        await db.SaveChangesAsync(cancellationToken);
        if (integration.SyncRequestedAt is not null || followChanged)
        {
            await _bus.PublishAsync(NotificationChannels.Integrations, IntegrationType.Action1.ToString(), cancellationToken);
        }

        return ServiceResult.Ok();
    }

    /// <summary>
    /// Confirms that an endpoint moves to the Action1 organization of another client. Admins only: the Action1 agent an endpoint reports is
    /// only its own word, so somebody who knows the machine decides. It counts for the endpoint the admin saw, and the workers judge the
    /// move again before they ask Action1.
    /// </summary>
    /// <param name="endpointId">The endpoint shown when the admin confirmed (<see cref="IntegrationOperationView.ConfirmFor"/>).</param>
    public async Task<ServiceResult> ConfirmMoveAsync(Caller caller, Guid operationId, Guid endpointId, CancellationToken cancellationToken = default)
    {
        if (!caller.IsAdmin)
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.CreateSystem();
        var now = _time.GetUtcNow().UtcDateTime;
        var operation = await db.IntegrationOperations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == operationId && o.Kind == IntegrationOperationKind.MoveEndpoint, cancellationToken);
        if (operation is null)
        {
            return ServiceResult.NotFound("change");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var name = SafeText.Cut(caller.Name, 200);
        var confirmed = await db.IntegrationOperations
            .Where(o => o.Id == operationId && o.ClaimedByEndpointId == endpointId && o.ConfirmedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.ConfirmedAt, now)
                .SetProperty(o => o.ConfirmedByUserId, caller.UserId)
                .SetProperty(o => o.ConfirmedByName, name)
                .SetProperty(o => o.NextAttemptAt, now), cancellationToken);
        if (confirmed == 0)
        {
            return ServiceResult.Fail("This move changed since the page was loaded, so nothing was confirmed. Reload the page and look at it again.");
        }

        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationMoveConfirmed, "Endpoint", endpointId.ToString(),
            operation.TargetClientId, new
            {
                Hostname = operation.Name,
                Action1EndpointId = operation.ExternalEndpointId,
                FromTenantId = operation.ExternalTenantId,
                Reason = operation.LastError
            }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await _bus.PublishAsync(NotificationChannels.Integrations, IntegrationType.Action1.ToString(), cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Drops a change Action1 still had to make (0.6.0), such as removing an organization that keeps its endpoints. What
    /// is already in Action1 stays as it is.
    /// </summary>
    public async Task<ServiceResult> DismissOperationAsync(Caller caller, Guid operationId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.IntegrationsManage))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.CreateSystem();
        var operation = await db.IntegrationOperations.SingleOrDefaultAsync(o => o.Id == operationId, cancellationToken);
        if (operation is null)
        {
            return ServiceResult.NotFound("change");
        }

        db.IntegrationOperations.Remove(operation);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationOperationDismissed, "Integration",
            operation.IntegrationId.ToString(), null, new
            {
                Kind = operation.Kind.ToString(),
                operation.Name,
                TenantId = operation.ExternalTenantId,
                GroupId = operation.ExternalGroupId,
                operation.LastError
            }), _time.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>Removes the integration with its mappings. The patch state Fleeto stored stays until its own cleanup.</summary>
    public async Task<ServiceResult> RemoveAction1Async(Caller caller, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.IntegrationsManage))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.CreateSystem();
        var integration = await db.Integrations.SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        if (integration is null)
        {
            return ServiceResult.NotFound("Action1 integration");
        }

        db.Integrations.Remove(integration);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationRemoved, "Integration", integration.Id.ToString(), null, new
        {
            Type = IntegrationType.Action1.ToString(),
            integration.CredentialName
        }), _time.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Asks the workers to contact Action1 with the stored credentials and read its organizations. Web is on a network
    /// without outbound access, so it records the request and notifies; the result appears on the integration row.
    /// </summary>
    public async Task<ServiceResult> RequestTestAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.IntegrationsManage))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.CreateSystem();
        var integration = await db.Integrations.SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        if (integration is null)
        {
            return ServiceResult.NotFound("Action1 integration");
        }

        integration.SyncRequestedAt = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        await _bus.PublishAsync(NotificationChannels.Integrations, IntegrationType.Action1.ToString(), cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Maps one Action1 organization to one client, replacing what that client was mapped to. Another organization needs an admin and
    /// <paramref name="code"/>.
    /// </summary>
    public async Task<ServiceResult> SaveMappingAsync(Caller caller, Guid clientId, string tenantId, string tenantName, string? code = null,
        CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.IntegrationsManage))
        {
            return ServiceResult.Forbidden();
        }

        tenantId = (tenantId ?? string.Empty).Trim();
        if (tenantId.Length is 0 or > 200)
        {
            return ServiceResult.Fail("Choose the Action1 organization to map to this client.");
        }

        await using var db = _dbFactory.CreateSystem();
        var integration = await db.Integrations.Include(i => i.Mappings)
            .SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1, cancellationToken);
        if (integration is null)
        {
            return ServiceResult.NotFound("Action1 integration");
        }

        var client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(c => c.Id == clientId, cancellationToken);
        if (client is null)
        {
            return ServiceResult.NotFound("client");
        }

        if (integration.Mappings.FirstOrDefault(m => m.ExternalTenantId == tenantId && m.ClientId != clientId) is { } taken)
        {
            var other = await db.Clients.AsNoTracking().Where(c => c.Id == taken.ClientId).Select(c => c.Code).FirstOrDefaultAsync(cancellationToken);
            return ServiceResult.Fail($"That Action1 organization is already mapped to client {other}. Remove that mapping first.");
        }

        var mapping = integration.Mappings.FirstOrDefault(m => m.ClientId == clientId);
        if (mapping?.ExternalTenantId != tenantId && await AccountProblemAsync(caller, code, "Mapping an Action1 organization") is { } accountProblem)
        {
            return ServiceResult.Fail(accountProblem);
        }

        if (mapping is null)
        {
            mapping = new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = clientId, CreatedAt = _time.GetUtcNow().UtcDateTime
            };
            // Added to the set, not only to the collection: the id is set here, and EF reads a set key on a row it meets
            // through a navigation as a row that already exists.
            db.IntegrationMappings.Add(mapping);
            integration.Mappings.Add(mapping);
        }

        if (mapping.ExternalTenantId != tenantId)
        {
            // The link belongs to the organization; the workers read the one of the new organization (only they can, by a trigger).
            mapping.AgentInstallerUrl = string.Empty;
            mapping.AgentInstallerReadAt = null;
        }

        mapping.ExternalTenantId = tenantId;
        mapping.ExternalTenantName = Trim(tenantName ?? string.Empty, 200) ?? string.Empty;
        // The name the organization has now: while Action1 follows clients, the workers give it the client code and name.
        mapping.SyncedName = mapping.ExternalTenantName;
        integration.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationMappingChanged, "Integration", integration.Id.ToString(),
            clientId, new { Type = IntegrationType.Action1.ToString(), client.Code, TenantId = tenantId, TenantName = mapping.ExternalTenantName }),
            integration.UpdatedAt));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>Removes one mapping. The client keeps its endpoints; they simply have no patch state any more.</summary>
    public async Task<ServiceResult> RemoveMappingAsync(Caller caller, Guid mappingId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.IntegrationsManage))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.CreateSystem();
        var mapping = await db.IntegrationMappings.SingleOrDefaultAsync(m => m.Id == mappingId, cancellationToken);
        if (mapping is null)
        {
            return ServiceResult.NotFound("mapping");
        }

        db.IntegrationMappings.Remove(mapping);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationMappingChanged, "Integration", mapping.IntegrationId.ToString(),
            mapping.ClientId, new { Change = "removed", TenantId = mapping.ExternalTenantId, mapping.ExternalTenantName }),
            _time.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    private static IntegrationView ToView(Integration integration, IReadOnlyDictionary<Guid, IntegrationClient> clients) =>
        new(integration.Id, integration.Type, integration.Enabled, integration.Region ?? Action1Region.Europe, integration.CredentialName,
            integration.Status, integration.StatusMessage, integration.LastAttemptAt, integration.LastSuccessAt,
            integration.Mappings
                .Select(m => new IntegrationMappingView(m.Id, m.ClientId,
                    clients.TryGetValue(m.ClientId, out var c) ? c.Code : string.Empty,
                    clients.TryGetValue(m.ClientId, out var name) ? name.Name : string.Empty,
                    m.ExternalTenantId, m.ExternalTenantName, m.AgentInstallerUrl))
                .OrderBy(m => m.ClientCode).ToList(),
            integration.UpdatedAt, integration.SyncRequestedAt is not null, ReadTenants(integration), integration.TenantsUpdatedAt,
            integration.FollowClients, integration.FollowMessage);

    /// <summary>The tenants the workers stored. Unreadable JSON gives an empty list rather than an error page.</summary>
    private static IReadOnlyList<ExternalTenant> ReadTenants(Integration integration)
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

    private static string? Trim(string? value, int max = 1000) =>
        string.IsNullOrEmpty(value) ? null : SafeText.Cut(value, max);
}
