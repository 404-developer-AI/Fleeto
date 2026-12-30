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
/// Where the Action1 agent installer of this organization is downloaded (0.4.0 step 3), as the workers read it from Action1. Empty means
/// Fleeto cannot install that agent for this client.
/// </param>
/// <param name="PatchReadAt">When the patch state of the organization was last read as a whole (after 0.9.1); null while it never was.</param>
/// <param name="PatchReadError">Why the last read failed, with the next step (after 0.9.1); null when it worked.</param>
/// <param name="InstallerWaits">The link is new or changed, and Fleeto installs nothing with it until an admin confirms it (0.9.1).</param>
/// <param name="InstallerConfirmedBy">Who confirmed the link as it is now; null while nobody did.</param>
public sealed record IntegrationMappingView(Guid Id, Guid ClientId, string ClientCode, string ClientName, string TenantId, string TenantName,
    string AgentInstallerUrl, bool InstallerWaits = false, string? InstallerConfirmedBy = null, DateTime? InstallerConfirmedAt = null,
    DateTime? PatchReadAt = null, string? PatchReadError = null);

/// <summary>An installer link as an admin saw it when confirming, so nothing else is confirmed than what was on the screen (0.9.1).</summary>
public sealed record ShownInstallerLink(Guid MappingId, string TenantId, string Url);

/// <summary>
/// A change Action1 still has to make because the integration follows clients and sites (0.6.0), for Settings.
/// </summary>
/// <param name="LastError">Why the last attempt failed, or what an admin has to know to confirm a move; null while it has not been tried.</param>
/// <param name="ConfirmFor">The endpoint a move to another client waits for an admin for; null when there is nothing to confirm.</param>
/// <param name="FromClient">The client a move leaves, by its code and name; null when its organization is not mapped.</param>
/// <param name="ToClient">The client a move goes to.</param>
/// <param name="Confirmed">An admin confirmed the move, or chose a new organization, and Action1 still has to make it.</param>
/// <param name="ClientId">The client a new organization is for.</param>
/// <param name="ProposedTenant">
/// The unmapped organization with the name of a new client an admin decides about (0.9.1); null when there is nothing to decide.
/// </param>
public sealed record IntegrationOperationView(Guid Id, IntegrationOperationKind Kind, string Name, int Attempts, string? LastError,
    DateTime NextAttemptAt, DateTime CreatedAt, Guid? ConfirmFor = null, string? FromClient = null, string? ToClient = null, bool Confirmed = false,
    Guid? ClientId = null, ExternalTenant? ProposedTenant = null)
{
    /// <summary>Fleeto did not carry it out and does not try again; <see cref="LastError"/> says why.</summary>
    public bool IsStopped => NextAttemptAt >= IntegrationOperation.Never;
}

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
/// <param name="Automations">The automations of patch policies Fleeto has in Action1, or may have (0.9.1).</param>
/// <param name="AutomationsWithProblem">How many of them Fleeto could not bring in step or delete.</param>
/// <param name="AutomationProblem">Why, for the first of them.</param>
/// <param name="RemovalRequestedAt">When an admin asked to remove the integration; Fleeto deletes its automations in Action1 first (0.9.1).</param>
public sealed record IntegrationView(Guid Id, IntegrationType Type, bool Enabled, Action1Region Region, string CredentialName,
    IntegrationStatus Status, string? StatusMessage, DateTime? LastAttemptAt, DateTime? LastSuccessAt,
    IReadOnlyList<IntegrationMappingView> Mappings, DateTime UpdatedAt, bool TestPending,
    IReadOnlyList<ExternalTenant> Tenants, DateTime? TenantsUpdatedAt, bool FollowClients = false, string? FollowMessage = null,
    IReadOnlyList<IntegrationOperationView>? Operations = null, int Automations = 0, int AutomationsWithProblem = 0, string? AutomationProblem = null,
    DateTime? RemovalRequestedAt = null, string? RemovalRequestedBy = null);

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
        var tenants = ReadTenants(integration);
        var clientOfTenant = integration.Mappings.GroupBy(m => m.ExternalTenantId).ToDictionary(g => g.Key, g => g.First().ClientId);
        var operations = (await db.IntegrationOperations.AsNoTracking().Where(o => o.IntegrationId == integration.Id)
                .OrderBy(o => o.CreatedAt).Take(200)
                .ToListAsync(cancellationToken))
            .Select(o =>
            {
                var move = o.Kind == IntegrationOperationKind.MoveEndpoint;
                var create = o.Kind == IntegrationOperationKind.CreateTenant;
                return new IntegrationOperationView(o.Id, o.Kind, o.Name, o.Attempts, o.LastError, o.NextAttemptAt, o.CreatedAt,
                    move && o.ConfirmedAt is null ? o.ClaimedByEndpointId : null,
                    move && clientOfTenant.TryGetValue(o.ExternalTenantId, out var from) ? ClientOf(from) : null,
                    move ? ClientOf(o.TargetClientId) : null,
                    (move || create) && o.ConfirmedAt is not null,
                    create ? o.TargetClientId : null,
                    create && o.ConfirmedAt is null && o.ExternalTenantId.Length > 0
                        ? tenants.FirstOrDefault(t => t.Id == o.ExternalTenantId) ?? new ExternalTenant(o.ExternalTenantId, o.ExternalTenantId)
                        : null);
            })
            .ToList();
        var automations = await db.IntegrationAutomations.AsNoTracking().Where(a => a.IntegrationId == integration.Id)
            .OrderBy(a => a.UpdatedAt)
            .Select(a => new { InProduct = a.ExternalAutomationId != null || a.CreateStartedAt != null, a.LastError, a.RemovalFailedAt })
            .ToListAsync(cancellationToken);

        return ToView(integration, clients) with
        {
            Operations = operations,
            Automations = automations.Count(a => a.InProduct),
            AutomationsWithProblem = automations.Count(a => a.LastError is not null),
            // While the integration is being removed only what went wrong since then counts: an earlier problem says nothing about it.
            AutomationProblem = automations.FirstOrDefault(a => a.LastError is not null &&
                (integration.RemovalRequestedAt is not { } asked || a.RemovalFailedAt >= asked))?.LastError,
            RemovalRequestedAt = integration.RemovalRequestedAt,
            RemovalRequestedBy = integration.RemovalRequestedByName
        };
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
        if (integration?.RemovalRequestedAt is not null)
        {
            return ServiceResult.Fail("The Action1 integration is being removed. Choose Keep the integration first, or wait until it is gone.");
        }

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

    /// <summary>
    /// Lets Fleeto create an organization for a new client although Action1 has an unmapped one with its name (0.9.1). Admins only, and for
    /// the organization that was shown. Mapping that organization instead is <see cref="SaveMappingAsync"/>, with a fresh code.
    /// </summary>
    public async Task<ServiceResult> CreateNewTenantAsync(Caller caller, Guid operationId, string shownTenantId, CancellationToken cancellationToken = default)
    {
        if (!caller.IsAdmin)
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.CreateSystem();
        var now = _time.GetUtcNow().UtcDateTime;
        var operation = await db.IntegrationOperations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == operationId && o.Kind == IntegrationOperationKind.CreateTenant, cancellationToken);
        if (operation is null)
        {
            return ServiceResult.NotFound("change");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var name = SafeText.Cut(caller.Name, 200);
        var chosen = await db.IntegrationOperations
            .Where(o => o.Id == operationId && o.ExternalTenantId == shownTenantId && o.ConfirmedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.ConfirmedAt, now)
                .SetProperty(o => o.ConfirmedByUserId, caller.UserId)
                .SetProperty(o => o.ConfirmedByName, name)
                .SetProperty(o => o.NextAttemptAt, now), cancellationToken);
        if (chosen == 0)
        {
            return ServiceResult.Fail("This change is different now from what the page showed, so nothing was decided. Reload the page and look at it again.");
        }

        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationNewTenantChosen, "Integration", operation.IntegrationId.ToString(),
            operation.TargetClientId, new { operation.Name, NotMappedTenantId = shownTenantId }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await _bus.PublishAsync(NotificationChannels.Integrations, IntegrationType.Action1.ToString(), cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Confirms that these installer links belong to the organizations of these clients (0.9.1). The answer of Action1 does not say so, and an
    /// agent installed with the link of another organization puts the endpoint under whoever manages that one, so an admin compares them with
    /// the Action1 console. One fresh code confirms every link that was shown; fleeto-signer signs an installation only with a confirmed link.
    /// </summary>
    public async Task<ServiceResult> ConfirmInstallerLinksAsync(Caller caller, IReadOnlyList<ShownInstallerLink> shown, string? code,
        CancellationToken cancellationToken = default)
    {
        if (!caller.IsAdmin)
        {
            return ServiceResult.Fail("Only an admin can confirm an installer link, because it decides who manages the endpoints it is used on. Ask an admin.");
        }

        if (shown.Count == 0 || shown.Any(l => !Action1AgentInstall.IsValidInstallerUrl(l.Url)))
        {
            return ServiceResult.Fail("There is no installer link to confirm. Reload the page.");
        }

        if (await FreshTotp.VerifyAsync(_scopeFactory, caller, code, "Confirming an installer link", _time.GetUtcNow()) is { } codeProblem)
        {
            return ServiceResult.Fail(codeProblem);
        }

        await using var db = _dbFactory.CreateSystem();
        var now = _time.GetUtcNow().UtcDateTime;
        var name = SafeText.Cut(caller.Name, 200);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        foreach (var link in shown)
        {
            var mapping = await db.IntegrationMappings.AsNoTracking().SingleOrDefaultAsync(m => m.Id == link.MappingId, cancellationToken);
            var hash = mapping is null ? null : Action1AgentInstall.ConfirmationHash(mapping.ClientId, link.TenantId, link.Url);
            if (mapping is null || await db.IntegrationMappings
                    .Where(m => m.Id == link.MappingId && m.ExternalTenantId == link.TenantId && m.AgentInstallerUrl == link.Url)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(m => m.AgentInstallerConfirmedSha256, hash)
                        .SetProperty(m => m.AgentInstallerConfirmedAt, now)
                        .SetProperty(m => m.AgentInstallerConfirmedByName, name), cancellationToken) == 0)
            {
                return ServiceResult.Fail("A link or its organization changed since the page was loaded, so nothing was confirmed. Reload the page and look at the links again.");
            }

            // The whole link, unlike in the audit entry of a job: this is the record of what the admin vouched for.
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationInstallerConfirmed, "Integration", mapping.IntegrationId.ToString(),
                mapping.ClientId, new { TenantId = link.TenantId, TenantName = mapping.ExternalTenantName, link.Url }), now));
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Removes the integration with its mappings. While Action1 holds automations of Fleeto it is only switched off here (0.9.1): the workers
    /// delete those first and then the integration, so Action1 does not go on patching with a schedule nobody sees any more. The patch state
    /// Fleeto stored stays until its own cleanup.
    /// </summary>
    /// <param name="leaveAutomations">
    /// Remove it now and leave the automations in Action1, where they go on: for an Action1 that cannot be reached any more. Admins only, after
    /// the ordinary removal was asked for.
    /// </param>
    public async Task<ServiceResult> RemoveAction1Async(Caller caller, bool leaveAutomations = false, CancellationToken cancellationToken = default)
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

        var now = _time.GetUtcNow().UtcDateTime;
        var automations = await db.IntegrationAutomations.AsNoTracking().Where(a => a.IntegrationId == integration.Id)
            .Select(a => new { a.ExternalTenantId, a.ExternalAutomationId }).ToListAsync(cancellationToken);
        if (leaveAutomations && (!caller.IsAdmin || integration.RemovalRequestedAt is null))
        {
            return ServiceResult.Fail("Only an admin can leave the automations in Action1, and only after Fleeto was asked to delete them.");
        }

        if (automations.Count > 0 && !leaveAutomations)
        {
            integration.RemovalRequestedAt = now;
            integration.RemovalRequestedByName = SafeText.Cut(caller.Name, 200);
            // Everything else that talks to Action1 stops now; only the deletion of the automations goes on.
            integration.Enabled = false;
            integration.UpdatedAt = now;
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationRemovalRequested, "Integration", integration.Id.ToString(), null,
                new { Type = IntegrationType.Action1.ToString(), integration.CredentialName, Automations = automations.Count }), now));
            await db.SaveChangesAsync(cancellationToken);
            await _bus.PublishAsync(NotificationChannels.Integrations, IntegrationType.Action1.ToString(), cancellationToken);
            return ServiceResult.Ok();
        }

        db.Integrations.Remove(integration);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationRemoved, "Integration", integration.Id.ToString(), null, new
        {
            Type = IntegrationType.Action1.ToString(),
            integration.CredentialName,
            // What goes on in Action1, so it can be found there later.
            AutomationsLeft = automations.Where(a => a.ExternalAutomationId is not null).Take(200)
                .Select(a => new { TenantId = a.ExternalTenantId, AutomationId = a.ExternalAutomationId }).ToList()
        }), now));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Stops a removal that is not finished (0.9.1). The integration stays switched off, so somebody looks at it first; automations that were
    /// deleted meanwhile are made again once it is switched on.
    /// </summary>
    public async Task<ServiceResult> KeepAction1Async(Caller caller, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.IntegrationsManage))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.CreateSystem();
        var integration = await db.Integrations.SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1 && i.RemovalRequestedAt != null, cancellationToken);
        if (integration is null)
        {
            return ServiceResult.NotFound("removal of the Action1 integration");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        (integration.RemovalRequestedAt, integration.RemovalRequestedByName, integration.UpdatedAt) = (null, null, now);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.IntegrationChanged, "Integration", integration.Id.ToString(), null,
            new { Change = "removal stopped", Type = IntegrationType.Action1.ToString(), integration.CredentialName, integration.Enabled }), now));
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
            (mapping.PatchReadAt, mapping.PatchReadError, mapping.PatchReadFailingSince) = (null, null, null);
            (mapping.AgentInstallerConfirmedSha256, mapping.AgentInstallerConfirmedAt, mapping.AgentInstallerConfirmedByName) = (null, null, null);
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
        // The client has its organization: the question which one it gets, or the creation that still waited, is answered.
        await db.IntegrationOperations.Where(o => o.IntegrationId == integration.Id && o.Kind == IntegrationOperationKind.CreateTenant && o.TargetClientId == clientId)
            .ExecuteDeleteAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>Removes one mapping. The client keeps its endpoints; the workers forget their patch state of Action1 within minutes.</summary>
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
                .Select(m => (m, Confirmed: Action1AgentInstall.IsConfirmed(m)))
                .Select(x => new IntegrationMappingView(x.m.Id, x.m.ClientId,
                    clients.TryGetValue(x.m.ClientId, out var c) ? c.Code : string.Empty,
                    clients.TryGetValue(x.m.ClientId, out var name) ? name.Name : string.Empty,
                    x.m.ExternalTenantId, x.m.ExternalTenantName, x.m.AgentInstallerUrl,
                    !x.Confirmed && Action1AgentInstall.IsValidInstallerUrl(x.m.AgentInstallerUrl),
                    x.Confirmed ? x.m.AgentInstallerConfirmedByName : null,
                    x.Confirmed ? x.m.AgentInstallerConfirmedAt : null, x.m.PatchReadAt, x.m.PatchReadError))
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
