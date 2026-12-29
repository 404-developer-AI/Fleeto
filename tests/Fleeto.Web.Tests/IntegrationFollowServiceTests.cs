using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Guarantees of following clients and sites in Action1 on the web side (0.6.0): what Action1 has to do for a new or
/// deleted client or site is recorded in the same unit of work as the change, only while the integration follows clients,
/// also for a technician limited to clients; a mapping made by hand is in step with its client; and only admins dismiss.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class IntegrationFollowServiceTests
{
    private readonly WebFixture _fixture;

    public IntegrationFollowServiceTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private IntegrationService Integrations => _fixture.Services.GetRequiredService<IntegrationService>();
    private ClientService Clients => _fixture.Services.GetRequiredService<ClientService>();
    private SiteService Sites => _fixture.Services.GetRequiredService<SiteService>();

    private static string Code() => "F" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));

    /// <summary>As an admin with a fresh code, which another account needs.</summary>
    private async Task<ServiceResult> SaveAccountAsync(Action1Input input)
    {
        var (admin, code) = await _fixture.AdminWithCodeAsync();
        return await Integrations.SaveAction1Async(admin, input, code);
    }

    private async Task<ServiceResult> MapWithCodeAsync(Guid clientId, string tenantId, string name)
    {
        var (admin, code) = await _fixture.AdminWithCodeAsync();
        return await Integrations.SaveMappingAsync(admin, clientId, tenantId, name, code);
    }

    private async Task<Guid> SetUpAsync(bool follow)
    {
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.Integrations.RemoveRange(await db.Integrations.ToListAsync());
            await db.SaveChangesAsync();
        }

        var saved = await SaveAccountAsync(new Action1Input("api-key-follow@action1.com", "follow-secret-1", Action1Region.Europe, Enabled: true, FollowClients: follow));
        Assert.True(saved.Success);
        return (await Integrations.GetAction1Async(WebFixture.Admin()))!.Id;
    }

    private async Task<List<IntegrationOperation>> OperationsAsync(Guid integrationId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.IntegrationOperations.AsNoTracking().Where(o => o.IntegrationId == integrationId).ToListAsync();
    }

    private async Task MapAsync(Guid integrationId, Guid clientId, string tenantId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        db.IntegrationMappings.Add(new IntegrationMapping
        {
            Id = Guid.NewGuid(), IntegrationId = integrationId, ClientId = clientId, ExternalTenantId = tenantId,
            ExternalTenantName = "Org " + tenantId, CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_new_client_asks_for_an_organization_only_while_Action1_follows_clients()
    {
        var off = await SetUpAsync(follow: false);
        Assert.True((await Clients.CreateAsync(WebFixture.Technician(), Code(), "Not followed", null)).Success);
        Assert.Empty(await OperationsAsync(off));

        var on = await SetUpAsync(follow: true);
        var created = await Clients.CreateAsync(WebFixture.Technician(), Code(), "Followed client", null);

        Assert.True(created.Success);
        var operation = Assert.Single(await OperationsAsync(on));
        Assert.Equal(IntegrationOperationKind.CreateTenant, operation.Kind);
        Assert.Equal(created.Value, operation.TargetClientId);
        Assert.Equal("Followed client", operation.Name);
    }

    [Fact]
    public async Task Deleting_a_mapped_client_asks_to_remove_its_organization()
    {
        var integrationId = await SetUpAsync(follow: true);
        var client = await _fixture.Database.CreateClientAsync(Code());
        await MapAsync(integrationId, client.Id, "org-delete-me");

        var deleted = await Clients.DeleteAsync(WebFixture.Technician(), client.Id, client.Code);

        Assert.True(deleted.Success);
        var operation = Assert.Single(await OperationsAsync(integrationId));
        Assert.Equal(IntegrationOperationKind.DeleteTenant, operation.Kind);
        Assert.Equal("org-delete-me", operation.ExternalTenantId);
        Assert.Null(operation.TargetClientId);
    }

    [Fact]
    public async Task Deleting_a_site_with_an_endpoint_group_asks_to_remove_the_group_also_for_a_technician_limited_to_the_client()
    {
        var integrationId = await SetUpAsync(follow: true);
        var client = await _fixture.Database.CreateClientAsync(Code());
        await _fixture.Database.CreateSiteAsync(client.Id, "Stays");
        var site = await _fixture.Database.CreateSiteAsync(client.Id, "Goes");
        await MapAsync(integrationId, client.Id, "org-sites-" + client.Code);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.IntegrationSiteGroups.Add(new IntegrationSiteGroup
            {
                Id = Guid.NewGuid(), IntegrationId = integrationId, ClientId = client.Id, SiteId = site.Id,
                ExternalTenantId = "org-sites-" + client.Code, ExternalGroupId = "group-goes", SyncedName = "Goes", CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var technician = WebFixture.CallerWith(new RestrictedClientScope([client.Id]), FleetoRoles.Technician);
        Assert.True((await Sites.DeleteAsync(technician, site.Id)).Success);

        var operation = Assert.Single(await OperationsAsync(integrationId));
        Assert.Equal(IntegrationOperationKind.DeleteGroup, operation.Kind);
        Assert.Equal("group-goes", operation.ExternalGroupId);
        await using var read = _fixture.Database.DbFactory.CreateSystem();
        Assert.False(await read.IntegrationSiteGroups.AnyAsync(g => g.SiteId == site.Id));
    }

    [Fact]
    public async Task A_mapping_made_by_hand_keeps_the_organization_name_for_the_workers_and_the_switch_is_kept()
    {
        await SetUpAsync(follow: true);
        var client = await _fixture.Database.CreateClientAsync(Code());

        Assert.True((await MapWithCodeAsync(client.Id, "org-by-hand", "Another name")).Success);

        var view = await Integrations.GetAction1Async(WebFixture.Admin());
        Assert.True(view!.FollowClients);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        // The workers compare it with "[CODE] Name" and rename the organization.
        Assert.Equal("Another name", (await db.IntegrationMappings.AsNoTracking().SingleAsync(m => m.ClientId == client.Id)).SyncedName);
    }

    [Fact]
    public async Task Only_an_admin_confirms_a_move_between_clients_and_only_the_one_that_was_shown()
    {
        var integrationId = await SetUpAsync(follow: true);
        var from = await _fixture.Database.CreateClientAsync(Code());
        var to = await _fixture.Database.CreateClientAsync(Code());
        await MapAsync(integrationId, from.Id, "org-from-" + from.Code);
        await MapAsync(integrationId, to.Id, "org-to-" + to.Code);
        var (seen, other) = (Guid.NewGuid(), Guid.NewGuid());
        var move = new IntegrationOperation
        {
            Id = Guid.NewGuid(), IntegrationId = integrationId, Kind = IntegrationOperationKind.MoveEndpoint, TargetClientId = to.Id,
            ExternalTenantId = "org-from-" + from.Code, ExternalEndpointId = Guid.NewGuid().ToString(), Name = "MOVING", LastError = "Why",
            ClaimedByEndpointId = seen, NextAttemptAt = _fixture.Database.Time.GetUtcNow().UtcDateTime.AddHours(6), CreatedAt = DateTime.UtcNow
        };
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.IntegrationOperations.Add(move);
            await db.SaveChangesAsync();
        }

        // A role that manages integrations is not enough.
        var manager = new Caller(Guid.NewGuid(), "Manager", "manager@example.com", [FleetoRoles.Technician], AccessScope.Everything, "127.0.0.1",
            Granted: new HashSet<string>([Permissions.IntegrationsManage]));
        Assert.True(manager.Has(Permissions.IntegrationsManage));
        Assert.False((await Integrations.ConfirmMoveAsync(manager, move.Id, seen)).Success);
        Assert.False((await Integrations.ConfirmMoveAsync(WebFixture.Admin(), move.Id, other)).Success);
        var view = Assert.Single((await Integrations.GetAction1Async(WebFixture.Admin()))!.Operations!);
        Assert.Equal((seen, false), (view.ConfirmFor!.Value, view.Confirmed));
        Assert.StartsWith(from.Code, view.FromClient);
        Assert.StartsWith(to.Code, view.ToClient);

        Assert.True((await Integrations.ConfirmMoveAsync(WebFixture.Admin(), move.Id, seen)).Success);

        var stored = Assert.Single(await OperationsAsync(integrationId));
        Assert.NotNull(stored.ConfirmedAt);
        Assert.True(stored.NextAttemptAt < move.NextAttemptAt);
        await using var read = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(to.Id, (await read.AuditEntries.AsNoTracking()
            .SingleAsync(a => a.Action == AuditActions.IntegrationMoveConfirmed && a.TargetId == seen.ToString())).ClientId);
        Assert.False((await Integrations.ConfirmMoveAsync(WebFixture.Admin(), move.Id, seen)).Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_admin_decides_whether_a_new_client_gets_the_organization_that_has_its_name(bool map)
    {
        var integrationId = await SetUpAsync(follow: true);
        var client = await _fixture.Database.CreateClientAsync(Code());
        var tenant = "org-proposed-" + client.Code;
        var create = new IntegrationOperation
        {
            Id = Guid.NewGuid(), IntegrationId = integrationId, Kind = IntegrationOperationKind.CreateTenant, TargetClientId = client.Id,
            ExternalTenantId = tenant, Name = client.Code, LastError = "Why", CreatedAt = DateTime.UtcNow,
            NextAttemptAt = _fixture.Database.Time.GetUtcNow().UtcDateTime.AddHours(6)
        };
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.IntegrationOperations.Add(create);
            await db.SaveChangesAsync();
        }

        var view = Assert.Single((await Integrations.GetAction1Async(WebFixture.Admin()))!.Operations!);
        Assert.Equal((tenant, client.Id), (view.ProposedTenant!.Id, view.ClientId!.Value));
        if (map)
        {
            Assert.False((await Integrations.SaveMappingAsync(WebFixture.Admin(), client.Id, tenant, "Name", "000000")).Success);
            Assert.True((await MapWithCodeAsync(client.Id, tenant, "Name")).Success);
            Assert.Empty(await OperationsAsync(integrationId));
            return;
        }

        var manager = new Caller(Guid.NewGuid(), "Manager", "manager@example.com", [FleetoRoles.Technician], AccessScope.Everything, "127.0.0.1",
            Granted: new HashSet<string>([Permissions.IntegrationsManage]));
        Assert.False((await Integrations.CreateNewTenantAsync(manager, create.Id, tenant)).Success);
        Assert.False((await Integrations.CreateNewTenantAsync(WebFixture.Admin(), create.Id, "org-another")).Success);
        Assert.True((await Integrations.CreateNewTenantAsync(WebFixture.Admin(), create.Id, tenant)).Success);
        var stored = Assert.Single(await OperationsAsync(integrationId));
        Assert.NotNull(stored.ConfirmedAt);
        Assert.True(stored.NextAttemptAt < create.NextAttemptAt);
        Assert.Null(Assert.Single((await Integrations.GetAction1Async(WebFixture.Admin()))!.Operations!).ProposedTenant);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task A_move_in_Fleeto_is_the_confirmation_only_for_an_admin_and_an_agent_nobody_else_reports(bool admin, bool reportedTwice, bool confirmed)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var integrationId = await SetUpAsync(follow: true);
        var from = await _fixture.Database.CreateClientAsync(Code());
        var to = await _fixture.Database.CreateClientAsync(Code());
        await MapAsync(integrationId, from.Id, "org-from-" + from.Code);
        await MapAsync(integrationId, to.Id, "org-to-" + to.Code);
        var source = await _fixture.Database.CreateSiteAsync(from.Id);
        var target = await _fixture.Database.CreateSiteAsync(to.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(source, EndpointTier.Managed, "MOVE-ACTION1");
        var other = await _fixture.Database.CreateEndpointAsync(target, EndpointTier.Managed, "OTHER-ACTION1");
        var action1Id = Guid.NewGuid().ToString();
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.EndpointPatchStates.Add(new EndpointPatchState
            {
                EndpointId = endpoint.Id, ClientId = from.Id, ExternalEndpointId = action1Id, ExternalTenantId = "org-from-" + from.Code,
                UpdatedAt = DateTime.UtcNow
            });
            db.InventorySnapshots.Add(new InventorySnapshot
            {
                EndpointId = endpoint.Id, ClientId = from.Id, ReceivedAt = DateTime.UtcNow, Hash = "h", Action1AgentId = action1Id
            });
            if (reportedTwice)
            {
                db.InventorySnapshots.Add(new InventorySnapshot
                {
                    EndpointId = other.Id, ClientId = to.Id, ReceivedAt = DateTime.UtcNow, Hash = "h", Action1AgentId = action1Id.ToUpperInvariant()
                });
            }

            await db.SaveChangesAsync();
        }

        var user = await _fixture.Database.CreateUserAsync(admin ? FleetoRoles.Admin : FleetoRoles.Technician);
        var caller = new Caller(user.Id, "Mover", "mover@example.com", [admin ? FleetoRoles.Admin : FleetoRoles.Technician], AccessScope.Everything, "127.0.0.1");
        var moved = await _fixture.Services.GetRequiredService<EndpointClientMoveService>()
            .MoveAsync(caller, endpoint.Id, new MoveToClientChoice(target.Id, false));

        Assert.True(moved.Success, moved.Problem);
        var operation = Assert.Single(await OperationsAsync(integrationId));
        Assert.Equal((IntegrationOperationKind.MoveEndpoint, to.Id), (operation.Kind, operation.TargetClientId!.Value));
        Assert.Equal(confirmed, operation.ConfirmedAt is not null);
        Assert.Equal(confirmed ? endpoint.Id : null, operation.ClaimedByEndpointId);
    }

    [Fact]
    public async Task Only_admins_dismiss_a_change_that_waits_for_Action1()
    {
        var integrationId = await SetUpAsync(follow: true);
        Assert.True((await Clients.CreateAsync(WebFixture.Technician(), Code(), "Dismissed", null)).Success);
        var operation = Assert.Single(await OperationsAsync(integrationId));

        Assert.False((await Integrations.DismissOperationAsync(WebFixture.Technician(), operation.Id)).Success);
        Assert.Single((await Integrations.GetAction1Async(WebFixture.Admin()))!.Operations!);

        Assert.True((await Integrations.DismissOperationAsync(WebFixture.Admin(), operation.Id)).Success);
        Assert.Empty(await OperationsAsync(integrationId));
    }
}
