using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Services;
using Fleeto.Testing;
using Fleeto.Web.Components.Shared;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Where one permission or a group that gives part of the instance ends (0.9.1): scripts start only through somebody who may run them, what
/// a user is shown or hands on never goes beyond its own permissions and groups, a change to something shared counts everywhere it is used,
/// a confirmation holds for what was shown, and one user never uses up what all clients share.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class PermissionBoundaryTests
{
    private readonly WebFixture _fixture;

    public PermissionBoundaryTests(WebFixture fixture) => _fixture = fixture;

    private T Get<T>() where T : notnull => _fixture.Services.GetRequiredService<T>();
    private TestDatabase Db => _fixture.Database;
    private DateTime Now => Db.Time.GetUtcNow().UtcDateTime;
    private static string Unique(string prefix) => prefix + " " + Guid.NewGuid().ToString("N")[..8];

    /// <summary>The caller of a user as CurrentUser builds it: its roles and permissions from the database, its scope from its groups.</summary>
    private async Task<Caller> LoadAsync(Guid userId)
    {
        await using var db = Db.DbFactory.CreateSystem();
        var (roles, granted) = await UserPermissions.LoadAsync(db, userId, CancellationToken.None);
        return new Caller(userId, "Limited user", "limited@example.com", roles, await UserAccessResolver.ScopeOfAsync(db, userId, CancellationToken.None),
            "127.0.0.1", Granted: granted);
    }

    private async Task<Guid> UserAsync(bool allClients, params string[] permissions) =>
        (await Db.CreateUserAsync(await Db.CreateRoleAsync(permissions), allClients: allClients)).Id;

    /// <summary>A user of a custom role with these permissions that sees every client.</summary>
    private async Task<Caller> EverywhereAsync(params string[] permissions) => await LoadAsync(await UserAsync(true, permissions));

    /// <summary>A user of a custom role with these permissions that sees one place only.</summary>
    private async Task<Caller> OnlyAsync(Guid? client, Guid? site, Guid? endpoint, params string[] permissions)
    {
        var user = await UserAsync(false, permissions);
        await Db.CreateGroupAsync(user, clientId: client, siteId: site, endpointId: endpoint);
        return await LoadAsync(user);
    }

    private async Task<(Client Client, Site Site, Endpoint Endpoint)> PlaceAsync(string hostname, EndpointTier tier = EndpointTier.Managed)
    {
        await Db.LoadTestLicenseAsync(3000);
        var client = await Db.CreateClientAsync();
        var site = await Db.CreateSiteAsync(client.Id, Unique("Site"));
        return (client, site, await Db.CreateEndpointAsync(site, tier, hostname));
    }

    private TaskInput TaskOf(Guid scriptId, bool enabled = true, bool alertOnFailure = true) => new(
        Unique("Task"), null, null, [TaskStepInput.Script(scriptId)], CheckAppliesTo.All, enabled, TaskScheduleKind.Daily, "UTC",
        DateOnly.FromDateTime(Now), 120, null, 1, WeekDays.None, 1, null, [], false, 10, true, TaskOverlap.Skip, alertOnFailure, AlertSeverity.Warning);

    private static CheckDefinitionInput ScriptCheck(Guid scriptId, CheckAppliesTo appliesTo = CheckAppliesTo.All) =>
        new(Unique("Script check"), CheckType.Script, 300, new Dictionary<string, string> { [CheckCatalog.ScriptParameter] = scriptId.ToString("D") },
            null, null, 1, appliesTo, true);

    private async Task<MonitoringTemplate> TemplateWithScriptAsync(Site? site = null, CheckAppliesTo appliesTo = CheckAppliesTo.All)
    {
        var (script, _) = await Db.CreateScriptAsync(null, Guid.NewGuid());
        var template = await Db.CreateMonitoringTemplateAsync(linkSite: site);
        var saved = await Get<MonitoringTemplateService>().SaveCheckAsync(WebFixtureBase.Admin(), template.Id, null, ScriptCheck(script.Id, appliesTo));
        Assert.True(saved.Success, saved.Problem);
        return template;
    }

    // ---- scripts start only through somebody who may run them ----

    [Fact]
    public async Task A_task_with_a_script_is_saved_switched_on_and_linked_only_by_somebody_who_may_run_scripts()
    {
        var (_, site, _) = await PlaceAsync("TASK-SCRIPT");
        var (script, _) = await Db.CreateScriptAsync(null, Guid.NewGuid());
        var tasks = Get<TaskService>();
        var editor = await EverywhereAsync(Permissions.ClientsView, Permissions.TasksView, Permissions.TasksEdit, Permissions.LinksEdit);
        var runner = await EverywhereAsync(Permissions.ClientsView, Permissions.TasksView, Permissions.TasksEdit, Permissions.LinksEdit,
            Permissions.ScriptsView, Permissions.ScriptsRun);

        Assert.Equal(ScriptChecks.TaskProblem, (await tasks.SaveAsync(editor, null, TaskOf(script.Id))).Problem);
        var saved = await tasks.SaveAsync(runner, null, TaskOf(script.Id, enabled: false));
        Assert.True(saved.Success, saved.Problem);

        Assert.False((await tasks.SetEnabledAsync(editor, saved.Value, true)).Success);
        Assert.True((await tasks.SetEnabledAsync(runner, saved.Value, true)).Success);
        Assert.False((await tasks.LinkAsync(editor, saved.Value, LinkLevel.Site, site.Id)).Success);
        Assert.True((await tasks.LinkAsync(runner, saved.Value, LinkLevel.Site, site.Id)).Success);
        // Switching off starts nothing.
        Assert.True((await tasks.SetEnabledAsync(editor, saved.Value, false)).Success);
    }

    [Fact]
    public async Task Another_class_or_site_never_starts_a_script_check_for_somebody_who_may_not_run_scripts()
    {
        var (client, site, endpoint) = await PlaceAsync("PLACE-SCRIPT");
        await TemplateWithScriptAsync(site, CheckAppliesTo.Server);
        var other = await Db.CreateSiteAsync(client.Id, Unique("Site"));
        await TemplateWithScriptAsync(other);
        var plain = await Db.CreateSiteAsync(client.Id, Unique("Site"));
        var endpoints = Get<EndpointService>();
        var editor = await EverywhereAsync(Permissions.ClientsView, Permissions.EndpointsEdit, Permissions.EndpointsMove);

        Assert.Equal(ScriptPlacementGuard.Problem, (await endpoints.SetClassOverrideAsync(editor, endpoint.Id, EndpointClass.Server)).Problem);
        Assert.Equal(ScriptPlacementGuard.Problem, (await endpoints.MoveAsync(editor, endpoint.Id, other.Id)).Problem);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            var stored = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id);
            Assert.Equal((site.Id, (EndpointClass?)null), (stored.SiteId, stored.ClassOverride));
        }

        Assert.True((await endpoints.MoveAsync(editor, endpoint.Id, plain.Id)).Success);
        Assert.True((await endpoints.MoveAsync(WebFixtureBase.Technician(), endpoint.Id, other.Id)).Success);
        // Losing script checks is always allowed.
        Assert.True((await endpoints.MoveAsync(editor, endpoint.Id, plain.Id)).Success);
    }

    [Fact]
    public async Task Moving_to_another_client_or_a_site_with_a_script_task_asks_the_same()
    {
        var (from, _, endpoint) = await PlaceAsync("PLACE-CLIENT");
        var to = await Db.CreateClientAsync();
        var checks = await Db.CreateSiteAsync(to.Id);
        await TemplateWithScriptAsync(checks);
        var tasks = await Db.CreateSiteAsync(from.Id, Unique("Site"));
        await Db.CreateTaskAsync(tasks);
        var mover = await EverywhereAsync(Permissions.ClientsView, Permissions.EndpointsMove, Permissions.EndpointsMoveClient);

        Assert.Equal(ScriptPlacementGuard.Problem,
            (await Get<EndpointClientMoveService>().MoveAsync(mover, endpoint.Id, new MoveToClientChoice(checks.Id, false))).Problem);
        Assert.Equal(ScriptPlacementGuard.Problem, (await Get<EndpointService>().MoveAsync(mover, endpoint.Id, tasks.Id)).Problem);
        await using var db = Db.DbFactory.CreateSystem();
        Assert.Equal(from.Id, await db.Endpoints.Where(e => e.Id == endpoint.Id).Select(e => e.ClientId).SingleAsync());
    }

    [Fact]
    public async Task A_client_template_with_a_script_check_makes_a_client_only_for_somebody_who_may_run_scripts()
    {
        var monitoring = await TemplateWithScriptAsync();
        var template = await Get<ClientTemplateService>().SaveAsync(WebFixtureBase.Admin(), null, new ClientTemplateInput(Unique("Scripts"), null,
            [new ClientTemplateSiteInput(null, "Main", null, ClassChoice.None, [monitoring.Id])]));
        Assert.True(template.Success, template.Problem);
        var maker = await EverywhereAsync(Permissions.ClientsView, Permissions.ClientsCreate, Permissions.ClientTemplatesView);
        var code = "S" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        var refused = await Get<ClientService>().CreateAsync(maker, code, "Scripts", template.Value);
        Assert.False(refused.Success);
        Assert.Contains("view and run scripts", refused.Problem);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            Assert.False(await db.Clients.AnyAsync(c => c.Code == code));
        }

        Assert.True((await Get<ClientService>().CreateAsync(WebFixtureBase.Technician(), code, "Scripts", template.Value)).Success);
    }

    [Fact]
    public async Task A_run_is_of_the_version_the_dialog_showed()
    {
        var (_, _, endpoint) = await PlaceAsync("RUN-VERSION");
        var technician = await LoadAsync((await Db.CreateUserAsync(FleetoRoles.Technician)).Id);
        var (script, _) = await Db.CreateScriptAsync(null, technician.UserId);
        Assert.True((await Get<ScriptService>().SaveVersionAsync(technician, script.Id, "Write-Output 'newer'", 300)).Success);
        var jobs = Get<JobService>();

        var stale = await jobs.RunAsync(technician, script.Id, [endpoint.Id], TimeSpan.FromHours(1), versionNumber: 1);
        Assert.Equal(ScriptRules.VersionChangedProblem(script.Name, 2), stale.Problem);
        Assert.True((await jobs.RunAsync(technician, script.Id, [endpoint.Id], TimeSpan.FromHours(1), versionNumber: 2)).Success);
    }

    [Fact]
    public async Task A_run_never_names_an_endpoint_outside_the_groups_of_the_user()
    {
        var (client, _, _) = await PlaceAsync("RUN-OWN");
        var (_, _, foreign) = await PlaceAsync("RUN-FOREIGN");
        var user = await OnlyAsync(client.Id, null, null, Permissions.ClientsView, Permissions.ScriptsView, Permissions.ScriptsRun, Permissions.JobsView);
        var (script, _) = await Db.CreateScriptAsync(null, user.UserId);

        var result = await Get<JobService>().RunAsync(user, script.Id, [foreign.Id], TimeSpan.FromHours(1));
        Assert.DoesNotContain("RUN-FOREIGN", result.Problem ?? string.Join(' ', result.Value!.Skipped.Select(s => s.Hostname + s.Problem).ToArray()));
        await using var db = Db.DbFactory.CreateSystem();
        Assert.False(await db.Jobs.AnyAsync(j => j.EndpointId == foreign.Id));
    }

    // ---- what a user sees ----

    [Fact]
    public async Task Alert_counts_are_shown_only_with_view_alerts()
    {
        var (client, site, endpoint) = await PlaceAsync("ALERT-COUNT");
        await using (var db = Db.DbFactory.CreateSystem())
        {
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, Kind = AlertKind.Offline, Severity = AlertSeverity.Critical,
                Title = "Offline", OpenedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        async Task<(int[] Counts, int Filtered)> CountsAsync(Caller caller)
        {
            var query = new EndpointListQuery(client.Id, null, null, null, EndpointStatusFilter.All, null);
            var row = Assert.Single((await Get<EndpointService>().ListAsync(caller, query)).Rows);
            var detail = (await Get<EndpointService>().GetAsync(caller, endpoint.Id))!;
            var tree = Assert.Single(await Get<ClientService>().ListTreeAsync(caller, client.Code));
            return ([row.OpenAlertCount, row.HasCriticalAlert ? 1 : 0, detail.OpenAlertCount,
                    Assert.Single(await Get<SiteService>().ListEndpointsAsync(caller, site.Id)).OpenAlertCount, tree.OpenAlertCount,
                    Assert.Single(await Get<ClientService>().ListAsync(caller, client.Code)).OpenAlertCount,
                    Assert.Single((await Get<ClientService>().GetAsync(caller, client.Id))!.Sites).OpenAlertCount],
                (await Get<EndpointService>().ListAsync(caller, query with { Status = EndpointStatusFilter.WithOpenAlerts })).TotalCount);
        }

        var without = await CountsAsync(await EverywhereAsync(Permissions.ClientsView));
        Assert.All(without.Counts, c => Assert.Equal(0, c));
        var with = await CountsAsync(await EverywhereAsync(Permissions.ClientsView, Permissions.AlertsView));
        Assert.All(with.Counts, c => Assert.Equal(1, c));
        Assert.Equal(1, with.Filtered);
    }

    [Fact]
    public async Task Recent_activity_leaves_out_the_administration_of_the_instance_without_the_audit_log()
    {
        var (client, _, _) = await PlaceAsync("ACTIVITY");
        await using (var db = Db.DbFactory.CreateSystem())
        {
            foreach (var id in new Guid?[] { null, client.Id })
            {
                db.AuditEntries.Add(new AuditEntry
                {
                    Time = Now, ClientId = id, ActorType = AuditActorType.User, ActorId = Guid.NewGuid().ToString(), ActorName = "Somebody",
                    Action = AuditActions.Logout, TargetType = "User", TargetId = Guid.NewGuid().ToString(), DetailsJson = "{}"
                });
            }

            await db.SaveChangesAsync();
        }

        var dashboard = Get<DashboardService>();
        Assert.DoesNotContain(await dashboard.GetRecentActivityAsync(await EverywhereAsync(Permissions.ClientsView), 50), a => a.ClientId is null);
        Assert.Contains(await dashboard.GetRecentActivityAsync(await EverywhereAsync(Permissions.ClientsView, Permissions.AuditView), 50), a => a.ClientId is null);
    }

    [Fact]
    public async Task After_a_move_the_new_client_sees_neither_the_history_nor_the_name_of_the_old_one()
    {
        var (from, _, endpoint) = await PlaceAsync("MOVED-HISTORY");
        var to = await Db.CreateClientAsync();
        var target = await Db.CreateSiteAsync(to.Id);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            db.AuditEntries.Add(new AuditEntry
            {
                Time = Now, ClientId = from.Id, ActorType = AuditActorType.User, ActorId = Guid.NewGuid().ToString(), ActorName = "Old technician",
                Action = AuditActions.EndpointClassChanged, TargetType = "Endpoint", TargetId = endpoint.Id.ToString(), DetailsJson = "{}"
            });
            await db.SaveChangesAsync();
        }

        var moved = await Get<EndpointClientMoveService>().MoveAsync(WebFixtureBase.Technician(), endpoint.Id, new MoveToClientChoice(target.Id, false));
        Assert.True(moved.Success, moved.Problem);

        foreach (var reader in new[]
                 {
                     await OnlyAsync(to.Id, null, null, Permissions.ClientsView, Permissions.HistoryView),
                     await OnlyAsync(null, target.Id, null, Permissions.ClientsView, Permissions.HistoryView),
                     await OnlyAsync(null, null, endpoint.Id, Permissions.ClientsView, Permissions.HistoryView)
                 })
        {
            var entries = await Get<EndpointService>().GetAuditAsync(reader, endpoint.Id);
            Assert.NotEmpty(entries);
            Assert.All(entries, e => Assert.Equal(to.Id, e.ClientId));
            Assert.All(entries, e => Assert.DoesNotContain(from.Code, e.DetailsJson));
            Assert.All(entries, e => Assert.DoesNotContain(from.Id.ToString(), e.DetailsJson));
        }
    }

    [Fact]
    public async Task Service_suggestions_come_only_from_endpoints_the_user_sees()
    {
        var (client, site, own) = await PlaceAsync("SERVICES-OWN");
        var hidden = await Db.CreateEndpointAsync(await Db.CreateSiteAsync(client.Id, Unique("Site")), EndpointTier.Managed, "SERVICES-HIDDEN");
        await using (var db = Db.DbFactory.CreateSystem())
        {
            foreach (var (endpoint, name) in new[] { (own, "OwnService"), (hidden, "HiddenService") })
            {
                db.InventorySnapshots.Add(new InventorySnapshot
                {
                    EndpointId = endpoint.Id, ClientId = client.Id, ReceivedAt = Now, Hash = "h",
                    ServicesJson = $$"""[{"name":"{{name}}","displayName":"{{name}}","state":"running"}]"""
                });
            }

            await db.SaveChangesAsync();
        }

        var template = await Db.CreateMonitoringTemplateAsync(clientId: client.Id, linkSite: site);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            db.SiteMonitoringTemplates.Add(new SiteMonitoringTemplate { SiteId = hidden.SiteId, ClientId = client.Id, MonitoringTemplateId = template.Id, CreatedAt = Now });
            await db.SaveChangesAsync();
        }

        var editor = await OnlyAsync(null, site.Id, null, Permissions.ClientsView, Permissions.MonitoringTemplatesView, Permissions.MonitoringTemplatesEdit);
        var names = (await Get<MonitoringTemplateService>().GetServicesAsync(editor, template.Id)).Select(s => s.Name).ToList();
        Assert.DoesNotContain("HiddenService", names);
        Assert.Contains("OwnService", names);
        var viewer = await EverywhereAsync(Permissions.ClientsView, Permissions.MonitoringTemplatesView);
        await Assert.ThrowsAsync<AccessDeniedException>(() => Get<MonitoringTemplateService>().GetServicesAsync(viewer, template.Id));
    }

    [Fact]
    public async Task Who_has_access_is_told_only_about_places_of_the_user_itself()
    {
        var (client, site, endpoint) = await PlaceAsync("REACH-OWN");
        var (foreign, foreignSite, foreignEndpoint) = await PlaceAsync("REACH-FOREIGN");
        var groups = Get<UserGroupService>();
        var user = await OnlyAsync(null, null, endpoint.Id, Permissions.ClientsView, Permissions.AccessView);

        Assert.NotNull(await groups.WhoCanReachAsync(user, AccessTargetKind.Endpoint, endpoint.Id));
        foreach (var (kind, id) in new[]
                 {
                     (AccessTargetKind.Client, foreign.Id), (AccessTargetKind.Site, foreignSite.Id), (AccessTargetKind.Endpoint, foreignEndpoint.Id),
                     (AccessTargetKind.Client, client.Id), (AccessTargetKind.Site, site.Id)
                 })
        {
            Assert.Null(await groups.WhoCanReachAsync(user, kind, id));
        }
    }

    // ---- what a user hands on ----

    [Fact]
    public async Task An_api_key_never_reads_more_than_its_maker()
    {
        var keys = Get<ApiKeyService>();
        var input = new ApiKeyInput(Unique("Key"), true, [], TimeSpan.FromDays(30));
        Assert.Equal(ApiKeyService.ReadProblem, (await keys.CreateAsync(await EverywhereAsync(Permissions.ApiKeysManage, Permissions.ClientsView), input)).Problem);
        var reader = await EverywhereAsync([Permissions.ApiKeysManage, .. BuiltInRoles.ReadOnlyPermissions]);
        Assert.True((await keys.CreateAsync(reader, input)).Success);
    }

    [Fact]
    public async Task A_role_is_judged_under_the_name_the_user_gets_it_by()
    {
        // The same text to a reader, written with one character or with a letter and a separate accent.
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (composed, decomposed) = ("Caf\u00E9 " + suffix, "Cafe\u0301 " + suffix);
        var roles = Get<RoleService>();
        var created = await roles.CreateAsync(WebFixtureBase.Admin(),
            new RoleInput(composed, null, [Permissions.ClientsView, Permissions.ScriptsView, Permissions.JobsView, Permissions.ScriptsRun]));
        Assert.True(created.Success, created.Problem);
        Assert.Contains("already exists", (await roles.CreateAsync(WebFixtureBase.Admin(), new RoleInput(decomposed, null, [Permissions.ClientsView]))).Problem);

        var manager = await EverywhereAsync(Permissions.ClientsView, Permissions.UsersManage, Permissions.RolesManage);
        var target = await UserAsync(true, Permissions.ClientsView);
        foreach (var name in new[] { composed, decomposed, composed.ToUpperInvariant() })
        {
            Assert.False((await Get<UserAdminService>().SetRolesAsync(manager, target, [name])).Success);
        }

        Assert.DoesNotContain(Permissions.ScriptsRun, (await LoadAsync(target)).Effective);
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("site")]
    [InlineData("client")]
    public async Task Deleting_the_last_exclusion_of_a_group_never_switches_on_administration(string excluded)
    {
        var (client, site, endpoint) = await PlaceAsync("EXCLUDED", EndpointTier.AgentOnly);
        await Db.CreateSiteAsync(client.Id, Unique("Site"));
        // Its role manages users, which counts only while its groups give every client: not with this exclusion.
        var member = await UserAsync(false, Permissions.ClientsView, Permissions.UsersManage);
        var group = await Db.CreateGroupAsync(member, allClients: true);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            db.UserGroupRules.Add(new UserGroupRule
            {
                Id = Guid.NewGuid(), GroupId = group, Kind = UserGroupRuleKind.Exclude, ClientId = excluded == "client" ? client.Id : null,
                SiteId = excluded == "site" ? site.Id : null, EndpointId = excluded == "endpoint" ? endpoint.Id : null
            });
            await db.SaveChangesAsync();
        }

        Assert.False((await LoadAsync(member)).Has(Permissions.UsersManage));
        async Task<ServiceResult> DeleteAsync(Caller caller) => excluded switch
        {
            "endpoint" => await Get<EndpointService>().DeleteAsync(caller, endpoint.Id),
            "site" => await Get<SiteService>().DeleteAsync(caller, site.Id),
            _ => await Get<ClientService>().DeleteAsync(caller, client.Id, client.Code)
        };
        if (excluded == "site")
        {
            await using var db = Db.DbFactory.CreateSystem();
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteDeleteAsync();
        }

        var deleter = await EverywhereAsync(Permissions.ClientsView, Permissions.EndpointsDelete, Permissions.SitesDelete, Permissions.ClientsDelete);
        var refused = await DeleteAsync(deleter);
        Assert.False(refused.Success);
        Assert.Contains("last exclusion of group", refused.Problem);
        Assert.False((await LoadAsync(member)).Has(Permissions.UsersManage));

        var byAdmin = await DeleteAsync(WebFixtureBase.Admin());
        Assert.True(byAdmin.Success, byAdmin.Problem);
    }

    [Fact]
    public async Task Deleting_the_last_two_exclusions_at_the_same_time_leaves_one()
    {
        var (_, site, first) = await PlaceAsync("EXCL-ONE", EndpointTier.AgentOnly);
        var second = await Db.CreateEndpointAsync(site, EndpointTier.AgentOnly, Unique("EXCL-TWO"));
        var member = await UserAsync(false, Permissions.ClientsView, Permissions.UsersManage);
        var group = await Db.CreateGroupAsync(member, allClients: true);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            foreach (var id in new[] { first.Id, second.Id })
            {
                db.UserGroupRules.Add(new UserGroupRule { Id = Guid.NewGuid(), GroupId = group, Kind = UserGroupRuleKind.Exclude, EndpointId = id });
            }

            await db.SaveChangesAsync();
        }

        var deleter = await EverywhereAsync(Permissions.ClientsView, Permissions.EndpointsDelete);
        // The first deletion waits on its endpoint, as it does for a certificate issued at that moment, while the second one starts.
        await using var issuing = Db.DbFactory.CreateSystem();
        await using var transaction = await issuing.Database.BeginTransactionAsync();
        await issuing.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Endpoints" WHERE "Id" = {first.Id} FOR UPDATE""");
        var one = Get<EndpointService>().DeleteAsync(deleter, first.Id);
        await Task.Delay(TimeSpan.FromSeconds(1));
        var two = Get<EndpointService>().DeleteAsync(deleter, second.Id);
        await Task.Delay(TimeSpan.FromSeconds(1));
        await transaction.CommitAsync();

        Assert.True((await one).Success);
        Assert.Contains("last exclusion of group", (await two).Problem);
        Assert.False((await LoadAsync(member)).Has(Permissions.UsersManage));
    }

    [Fact]
    public async Task A_waiting_endpoint_moves_only_between_sites_the_user_has_as_a_whole()
    {
        var (client, site, endpoint) = await PlaceAsync("WAITING", EndpointTier.AgentOnly);
        var own = await Db.CreateSiteAsync(client.Id, Unique("Site"));
        await using (var db = Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.ApprovalState, EndpointApprovalState.Pending));
        }

        var user = await UserAsync(false, Permissions.ClientsView, Permissions.EndpointsMove, Permissions.EndpointsApprove);
        await Db.CreateGroupAsync(user, siteId: own.Id);
        await Db.CreateGroupAsync(user, endpointId: endpoint.Id);

        Assert.Equal(ServiceResult.WholeSiteProblem, (await Get<EndpointService>().MoveAsync(await LoadAsync(user), endpoint.Id, own.Id)).Problem);
        await Db.CreateGroupAsync(user, siteId: site.Id);
        Assert.True((await Get<EndpointService>().MoveAsync(await LoadAsync(user), endpoint.Id, own.Id)).Success);
    }

    [Fact]
    public async Task Another_Action1_account_or_organization_needs_an_admin_with_a_fresh_code()
    {
        await using (var db = Db.DbFactory.CreateSystem())
        {
            await db.Integrations.ExecuteDeleteAsync();
        }

        var integrations = Get<IntegrationService>();
        var client = await Db.CreateClientAsync();
        var manager = await EverywhereAsync(Permissions.ClientsView, Permissions.IntegrationsManage);
        var input = new Action1Input("api-key-1@action1.com", "a-secret", Action1Region.Europe, true);
        Assert.False((await integrations.SaveAction1Async(manager, input)).Success);
        var (admin, code) = await _fixture.AdminWithCodeAsync();
        Assert.False((await integrations.SaveAction1Async(admin, input)).Success);
        Assert.False((await integrations.SaveAction1Async(admin, input, code == "000000" ? "000001" : "000000")).Success);
        (admin, code) = await _fixture.AdminWithCodeAsync();
        var saved = await integrations.SaveAction1Async(admin, input, code);
        Assert.True(saved.Success, saved.Problem);

        // What does not change the account stays with the permission.
        var paused = await integrations.SaveAction1Async(manager, input with { ClientSecret = null, Enabled = false });
        Assert.True(paused.Success, paused.Problem);
        Assert.False((await integrations.SaveAction1Async(manager, input with { ClientId = "api-key-2@action1.com" })).Success);
        Assert.False((await integrations.SaveMappingAsync(manager, client.Id, "org-1", "Organization")).Success);
        Assert.False((await integrations.SaveMappingAsync(admin, client.Id, "org-1", "Organization")).Success);
    }

    [Fact]
    public async Task Handing_the_second_factor_to_Microsoft_needs_an_admin_with_a_fresh_code()
    {
        var signIn = Get<SignInSettingsService>();
        var manager = await EverywhereAsync(Permissions.SignInManage);
        var input = new SignInInput(true, "11111111-2222-3333-4444-555555555555", "66666666-7777-8888-9999-aaaaaaaaaaaa", "secret",
            Now.Date.AddDays(90), MicrosoftHandlesSecondFactor: true);

        Assert.False((await signIn.SaveAsync(manager, input)).Success);
        Assert.False((await signIn.SaveAsync(WebFixtureBase.Admin(), input)).Success);
        var (admin, code) = await _fixture.AdminWithCodeAsync();
        var saved = await signIn.SaveAsync(admin, input, code);
        Assert.True(saved.Success, saved.Problem);
        // Another tenant or application while it is on decides who Microsoft vouches for.
        Assert.False((await signIn.SaveAsync(manager, input with { TenantId = "11111111-2222-3333-4444-666666666666" })).Success);
    }

    // ---- what is shared counts everywhere it is used ----

    [Fact]
    public async Task A_policy_or_template_in_a_client_template_is_changed_only_with_every_client()
    {
        var (client, site, _) = await PlaceAsync("SHARED");
        var policies = Get<PolicyService>();
        var input = new PolicyInput(Unique("Shared"), null, 60, 3600, 10, AlertSeverity.Warning);
        var policy = await policies.CreateAsync(WebFixtureBase.Admin(), null, input);
        Assert.True(policy.Success, policy.Problem);
        var monitoring = await Db.CreateMonitoringTemplateAsync(linkSite: site);
        var name = Unique("Blueprint");
        Assert.True((await Get<ClientTemplateService>().SaveAsync(WebFixtureBase.Admin(), null, new ClientTemplateInput(name, null,
            [new ClientTemplateSiteInput(null, "Main", null, policy.Value, [monitoring.Id])]))).Success);

        var user = await OnlyAsync(client.Id, null, null, Permissions.ClientsView, Permissions.PoliciesView, Permissions.PoliciesEdit,
            Permissions.MonitoringTemplatesView, Permissions.MonitoringTemplatesEdit);
        Assert.Contains("part of a client template", (await policies.UpdateAsync(user, policy.Value, input with { OfflineAlertAfterMinutes = 20 })).Problem);
        Assert.Contains("part of a client template", (await policies.DeleteAsync(user, policy.Value)).Problem);
        Assert.Contains("part of a client template", (await Get<MonitoringTemplateService>().DeleteAsync(user, monitoring.Id)).Problem);
        // Somebody who may change it is told before deleting.
        Assert.Contains(name, await Get<ClientTemplateService>().UsageTextAsync(WebFixtureBase.Admin(), TemplateKind.Policy, policy.Value));
    }

    [Fact]
    public async Task A_shared_task_with_runs_or_alerts_at_other_clients_is_not_deleted_by_a_limited_user()
    {
        var (client, site, _) = await PlaceAsync("TASK-OWN");
        var (other, otherSite, otherEndpoint) = await PlaceAsync("TASK-OTHER");
        var (task, _, _) = await Db.CreateTaskAsync(otherSite);
        var run = await Get<TaskService>().RunNowAsync(WebFixtureBase.Admin(), task.Id);
        Assert.True(run.Success, run.Problem);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            // Linked to the client of the user only, by now; what it did at the other client stays.
            await db.SiteAutomationTasks.Where(l => l.AutomationTaskId == task.Id).ExecuteDeleteAsync();
            db.SiteAutomationTasks.Add(new SiteAutomationTask { SiteId = site.Id, ClientId = client.Id, AutomationTaskId = task.Id, CreatedAt = Now });
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(), ClientId = other.Id, EndpointId = otherEndpoint.Id, Kind = AlertKind.Task, Target = task.Id.ToString(),
                Severity = AlertSeverity.Warning, Title = "Task failed", OpenedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var user = await OnlyAsync(client.Id, null, null, Permissions.ClientsView, Permissions.TasksView, Permissions.TasksEdit, Permissions.ScriptsView,
            Permissions.ScriptsRun);
        Assert.False((await Get<TaskService>().DeleteAsync(user, task.Id)).Success);
        Assert.False((await Get<TaskService>().SaveAsync(user, task.Id, TaskOf(task.ScriptId, alertOnFailure: false))).Success);
        await using var read = Db.DbFactory.CreateSystem();
        Assert.True(await read.AutomationTaskRuns.AnyAsync(r => r.AutomationTaskId == task.Id));
        Assert.True(await read.Alerts.AnyAsync(a => a.EndpointId == otherEndpoint.Id && a.State == AlertState.Open));
        Assert.True((await Get<TaskService>().DeleteAsync(WebFixtureBase.Admin(), task.Id)).Success);
    }

    [Fact]
    public async Task Following_a_client_template_is_confirmed_for_what_the_preview_showed()
    {
        var templates = Get<ClientTemplateService>();
        var client = await Db.CreateClientAsync();
        var input = new ClientTemplateInput(Unique("Preview"), null, [new ClientTemplateSiteInput(null, "Main", null, ClassChoice.None, [])]);
        var template = await templates.SaveAsync(WebFixtureBase.Admin(), null, input);
        var clients = Get<ClientService>();
        var admin = WebFixtureBase.Admin();
        var shown = (await clients.PreviewFollowTemplateAsync(admin, client.Id, template.Value)).Value!.Fingerprint;

        var monitoring = await Db.CreateMonitoringTemplateAsync();
        var siteId = (await templates.GetAsync(admin, template.Value))!.Sites[0].Id;
        Assert.True((await templates.SaveAsync(admin, template.Value, input with
        {
            Sites = [new ClientTemplateSiteInput(siteId, "Main", null, ClassChoice.None, [monitoring.Id])]
        })).Success);

        Assert.False((await clients.FollowTemplateAsync(admin, client.Id, template.Value, false, shown)).Success);
        Assert.False((await clients.FollowTemplateAsync(admin, client.Id, template.Value, false, null)).Success);
        var again = (await clients.PreviewFollowTemplateAsync(admin, client.Id, template.Value)).Value!.Fingerprint;
        var followed = await clients.FollowTemplateAsync(admin, client.Id, template.Value, false, again);
        Assert.True(followed.Success, followed.Problem);
    }

    // ---- one user never uses up what all clients share ----

    [Fact]
    public async Task One_user_has_a_limited_number_of_jobs_waiting_for_a_signature()
    {
        var (client, _, endpoint) = await PlaceAsync("BACKLOG");
        var technician = await LoadAsync((await Db.CreateUserAsync(FleetoRoles.Technician)).Id);
        var (script, version) = await Db.CreateScriptAsync(null, technician.UserId);
        await using (var db = Db.DbFactory.CreateSystem())
        {
            for (var i = 0; i < SigningBacklog.MaxWaitingPerUser; i++)
            {
                db.Jobs.Add(new Job
                {
                    Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, BatchId = Guid.NewGuid(), Type = JobType.Script, ScriptId = script.Id,
                    ScriptVersionId = version.Id, ScriptName = "Waiting", ScriptVersionNumber = 1, Language = ScriptLanguage.PowerShell, ScriptSha256 = version.Sha256,
                    TimeoutSeconds = 600, MaxOutputBytes = 1024, CreatedAt = Now, ValidUntil = Now.AddHours(1), InitiatedByUserId = technician.UserId,
                    InitiatedByName = "Technician"
                });
            }

            await db.SaveChangesAsync();
        }

        try
        {
            Assert.Equal(SigningBacklog.Problem, (await Get<JobService>().RunAsync(technician, script.Id, [endpoint.Id], TimeSpan.FromHours(1))).Problem);
            var colleague = await LoadAsync((await Db.CreateUserAsync(FleetoRoles.Technician)).Id);
            Assert.True((await Get<JobService>().RunAsync(colleague, script.Id, [endpoint.Id], TimeSpan.FromHours(1))).Success);
        }
        finally
        {
            await using var db = Db.DbFactory.CreateSystem();
            await db.Jobs.Where(j => j.InitiatedByUserId == technician.UserId).ExecuteDeleteAsync();
        }
    }

    // ---- notes ----

    [Fact]
    public void A_note_nested_too_deeply_to_format_is_shown_as_its_text()
    {
        var note = new string('>', 2000) + " <b>text</b>";
        var html = NoteMarkdown.ToHtml(note).Value;
        Assert.StartsWith("<pre", html);
        Assert.Contains("&lt;b&gt;text", html);
        Assert.DoesNotContain("<b>", html);
    }
}
