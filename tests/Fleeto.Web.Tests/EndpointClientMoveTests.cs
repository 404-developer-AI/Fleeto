using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Move to another client (0.9.0): needs its own permission and the whole of both clients, is refused while something runs, is audited
/// under both clients, and afterwards only users of the new client reach the endpoint.
/// </summary>
[Collection(WebCollection.Name)]
public class EndpointClientMoveTests
{
    private readonly WebFixture _fixture;

    public EndpointClientMoveTests(WebFixture fixture) => _fixture = fixture;

    private EndpointClientMoveService Service => _fixture.Services.GetRequiredService<EndpointClientMoveService>();

    private sealed record Setup(Client From, Client To, Site Source, Site Target, Endpoint Endpoint);

    private async Task<Setup> SetupAsync()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var from = await _fixture.Database.CreateClientAsync();
        var to = await _fixture.Database.CreateClientAsync();
        var source = await _fixture.Database.CreateSiteAsync(from.Id);
        var target = await _fixture.Database.CreateSiteAsync(to.Id);
        return new Setup(from, to, source, target, await _fixture.Database.CreateEndpointAsync(source, EndpointTier.Managed, "MOVE-CLIENT"));
    }

    private async Task<Caller> CallerAsync(string role, params (Guid? Client, Guid? Site)[] includes)
    {
        var user = await _fixture.Database.CreateUserAsync(role, allClients: false);
        foreach (var (client, site) in includes)
        {
            await _fixture.Database.CreateGroupAsync(user.Id, clientId: client, siteId: site);
        }

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var (roles, granted) = await UserPermissions.LoadAsync(db, user.Id, CancellationToken.None);
        return new Caller(user.Id, "Tess", "tess@example.com", roles, await UserAccessResolver.ScopeOfAsync(db, user.Id, CancellationToken.None), "127.0.0.1",
            Granted: granted);
    }

    private async Task<Guid> ClientOfAsync(Guid endpointId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.Endpoints.Where(e => e.Id == endpointId).Select(e => e.ClientId).SingleAsync();
    }

    [Fact]
    public async Task A_technician_with_both_clients_moves_the_endpoint()
    {
        var setup = await SetupAsync();
        var both = await CallerAsync(FleetoRoles.Technician, (setup.From.Id, null), (setup.To.Id, null));
        var options = await Service.GetOptionsAsync(both, setup.Endpoint.Id);
        Assert.Equal([setup.To.Id], options.Value!.Clients.Select(c => c.Id));

        var moved = await Service.MoveAsync(both, setup.Endpoint.Id, new MoveToClientChoice(setup.Target.Id, false));
        Assert.True(moved.Success, moved.Problem);
        Assert.Equal(setup.To.Id, await ClientOfAsync(setup.Endpoint.Id));

        var endpoints = _fixture.Services.GetRequiredService<EndpointService>();
        Assert.Null(await endpoints.GetAsync(await CallerAsync(FleetoRoles.Technician, (setup.From.Id, null)), setup.Endpoint.Id));
        Assert.NotNull(await endpoints.GetAsync(await CallerAsync(FleetoRoles.Technician, (setup.To.Id, null)), setup.Endpoint.Id));

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var id = setup.Endpoint.Id.ToString();
        var audited = await db.AuditEntries.Where(a => a.Action == AuditActions.EndpointMovedClient && a.TargetId == id).Select(a => a.ClientId).ToListAsync();
        Assert.Equal(new Guid?[] { setup.From.Id, setup.To.Id }.Order(), audited.Order());
        Assert.True(await db.ConfigChangeEvents.AnyAsync(e => e.Scope == ConfigChangeScope.Endpoint && e.ScopeId == setup.Endpoint.Id));
        Assert.Contains(id, _fixture.Database.Bus.PayloadsFor(NotificationChannels.Revocations));
    }

    [Fact]
    public async Task Without_the_permission_or_the_whole_of_both_clients_nothing_moves()
    {
        var setup = await SetupAsync();
        var choice = new MoveToClientChoice(setup.Target.Id, false);
        var siteMover = await _fixture.Database.CreateRoleAsync(Permissions.ClientsView, Permissions.EndpointsMove);
        Caller[] refused =
        [
            await CallerAsync(FleetoRoles.ReadOnly, (setup.From.Id, null), (setup.To.Id, null)),
            await CallerAsync(siteMover, (setup.From.Id, null), (setup.To.Id, null)),
            await CallerAsync(FleetoRoles.Technician, (setup.From.Id, null)),
            await CallerAsync(FleetoRoles.Technician, (setup.To.Id, null)),
            await CallerAsync(FleetoRoles.Technician, (null, setup.Source.Id), (setup.To.Id, null)),
            await CallerAsync(FleetoRoles.Technician, (setup.From.Id, null), (null, setup.Target.Id))
        ];
        foreach (var caller in refused)
        {
            Assert.False((await Service.MoveAsync(caller, setup.Endpoint.Id, choice)).Success);
        }

        Assert.Equal(setup.From.Id, await ClientOfAsync(setup.Endpoint.Id));
    }

    [Fact]
    public async Task An_open_remote_session_holds_the_move_with_the_next_step()
    {
        var setup = await SetupAsync();
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        var participant = await ConnectedParticipants.AddAsync(_fixture.Database, setup.Endpoint, user.Id);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.RemoteSessionParticipants.Where(p => p.Id == participant).ExecuteUpdateAsync(s => s.SetProperty(p => p.ConnectedAt, DateTime.UtcNow));
        }

        var refused = await Service.MoveAsync(WebFixtureBase.Admin(), setup.Endpoint.Id, new MoveToClientChoice(setup.Target.Id, false));
        Assert.Contains("remote session", refused.Problem);
        Assert.Equal(setup.From.Id, await ClientOfAsync(setup.Endpoint.Id));
    }

    [Fact]
    public async Task A_move_out_from_under_script_approval_needs_the_permission_to_approve_scripts()
    {
        var setup = await SetupAsync();
        var policy = await _fixture.Services.GetRequiredService<PolicyService>().CreateAsync(WebFixtureBase.Admin(), null,
            new PolicyInput("Approval " + Guid.NewGuid().ToString("N")[..6], null, 60, 3600, 10, AlertSeverity.Critical, ScriptApprovalRequired: true));
        Assert.True(policy.Success, policy.Problem);
        Assert.True((await _fixture.Services.GetRequiredService<LinkService>()
            .SetAsync(WebFixtureBase.Admin(), LinkLevel.Site, setup.Source.Id, new LinksInput(policy.Value, null, []))).Success);

        var choice = new MoveToClientChoice(setup.Target.Id, false);
        var technician = await CallerAsync(FleetoRoles.Technician, (setup.From.Id, null), (setup.To.Id, null));
        Assert.Equal(ScriptApprovalGuard.Problem, (await Service.MoveAsync(technician, setup.Endpoint.Id, choice)).Problem);
        Assert.Equal(setup.From.Id, await ClientOfAsync(setup.Endpoint.Id));

        Assert.True((await Service.MoveAsync(WebFixtureBase.Admin(), setup.Endpoint.Id, choice)).Success);
        Assert.Equal(setup.To.Id, await ClientOfAsync(setup.Endpoint.Id));
    }
}
