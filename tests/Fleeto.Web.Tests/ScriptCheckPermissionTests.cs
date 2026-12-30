using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// A script check runs its script on every endpoint it applies to, so adding, changing, enabling or copying one needs View scripts and
/// Run scripts, not only the permission to edit monitoring templates or checks. The configuration the signer would sign must not
/// carry a script that such a caller put there.
/// </summary>
[Collection(WebCollection.Name)]
public class ScriptCheckPermissionTests
{
    private readonly WebFixture _fixture;

    public ScriptCheckPermissionTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private MonitoringTemplateService Templates => _fixture.Services.GetRequiredService<MonitoringTemplateService>();
    private EndpointCheckService Checks => _fixture.Services.GetRequiredService<EndpointCheckService>();

    private async Task<Caller> CallerWithAsync(params string[] permissions)
    {
        var role = await _fixture.Database.CreateRoleAsync(permissions);
        var userId = (await _fixture.Database.CreateUserAsync(role)).Id;
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var (roles, granted) = await UserPermissions.LoadAsync(db, userId, CancellationToken.None);
        var scope = await UserAccessResolver.ScopeOfAsync(db, userId, CancellationToken.None);
        return new Caller(userId, "Checks only", "checks@example.com", roles, scope, "127.0.0.1", Granted: granted);
    }

    private static CheckDefinitionInput ScriptCheck(Guid scriptId, bool enabled = true, int interval = 300) =>
        new("Script check " + Guid.NewGuid().ToString("N")[..6], CheckType.Script, interval,
            new Dictionary<string, string> { [CheckCatalog.ScriptParameter] = scriptId.ToString("D") }, null, null, 1, CheckAppliesTo.All, enabled);

    private async Task<IReadOnlyList<string>> ConfiguredChecksAsync(Guid endpointId)
    {
        var builder = new AgentConfigBuilder(_fixture.Database.Licenses);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var built = await builder.BuildAsync(db, endpointId, _fixture.Database.InstanceId);
        return built!.Config.Checks.Select(c => c.Id).ToList();
    }

    private async Task<(Endpoint Endpoint, Site Site, Script Script)> SetupAsync(string hostname)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, hostname);
        var (script, _) = await _fixture.Database.CreateScriptAsync(null, Guid.NewGuid(), body: "Write-Output 'script check'");
        return (endpoint, site, script);
    }

    /// <summary>A check or a task runs the current version by itself, so saving a version runs it there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_version_of_a_script_that_runs_by_itself_needs_run_scripts(bool check)
    {
        var (_, site, script) = await SetupAsync("SCRIPTVERSION");
        var scripts = _fixture.Services.GetRequiredService<ScriptService>();
        var editor = await CallerWithAsync(Permissions.ClientsView, Permissions.ScriptsView, Permissions.ScriptsEdit);
        Assert.True((await scripts.SaveVersionAsync(editor, script.Id, "Write-Output 'unused'", 300)).Success);

        if (check)
        {
            var template = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: site);
            Assert.True((await Templates.SaveCheckAsync(WebFixtureBase.Admin(), template.Id, null, ScriptCheck(script.Id))).Success);
        }
        else
        {
            var (task, _, _) = await _fixture.Database.CreateTaskAsync(site);
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            db.AutomationTaskSteps.Add(new AutomationTaskStep { Id = Guid.NewGuid(), AutomationTaskId = task.Id, Position = 1, Kind = TaskStepKind.Script, ScriptId = script.Id });
            await db.SaveChangesAsync();
        }

        Assert.Equal(ScriptChecks.VersionProblem, (await scripts.SaveVersionAsync(editor, script.Id, "Write-Output 'changed'", 300)).Problem);
        var runner = await CallerWithAsync(Permissions.ClientsView, Permissions.ScriptsView, Permissions.ScriptsEdit, Permissions.ScriptsRun);
        Assert.True((await scripts.SaveVersionAsync(runner, script.Id, "Write-Output 'changed'", 300)).Success);
    }

    [Fact]
    public async Task Widening_the_class_of_a_template_with_a_script_check_needs_run_scripts()
    {
        var (_, site, script) = await SetupAsync("SCRIPTCLASS");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: site);
        var admin = WebFixtureBase.Admin();
        Assert.True((await Templates.SaveCheckAsync(admin, template.Id, null, ScriptCheck(script.Id))).Success);
        var editor = await CallerWithAsync(Permissions.ClientsView, Permissions.MonitoringTemplatesView, Permissions.MonitoringTemplatesEdit);

        Assert.True((await Templates.UpdateAsync(editor, template.Id, template.Name, null, CheckAppliesTo.Workstation)).Success);
        foreach (var wider in new[] { CheckAppliesTo.All, CheckAppliesTo.Server })
        {
            Assert.Equal(ScriptChecks.ClassProblem(template.Name), (await Templates.UpdateAsync(editor, template.Id, template.Name, null, wider)).Problem);
        }

        Assert.True((await Templates.UpdateAsync(admin, template.Id, template.Name, null, CheckAppliesTo.All)).Success);
    }

    [Fact]
    public async Task Widening_the_class_of_a_template_with_a_linked_script_task_needs_run_scripts()
    {
        var (_, site, script) = await SetupAsync("TASKCLASS");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: site);
        var (task, _, _) = await _fixture.Database.CreateTaskAsync(site);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            if (!await db.AutomationTaskSteps.AnyAsync(s => s.AutomationTaskId == task.Id && s.Kind == TaskStepKind.Script))
            {
                db.AutomationTaskSteps.Add(new AutomationTaskStep { Id = Guid.NewGuid(), AutomationTaskId = task.Id, Position = 1, Kind = TaskStepKind.Script, ScriptId = script.Id });
            }

            await db.AutomationTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, true));
            db.MonitoringTemplateAutomationTasks.Add(new MonitoringTemplateAutomationTask { MonitoringTemplateId = template.Id, AutomationTaskId = task.Id });
            await db.SaveChangesAsync();
        }

        var editor = await CallerWithAsync(Permissions.ClientsView, Permissions.MonitoringTemplatesView, Permissions.MonitoringTemplatesEdit);
        Assert.True((await Templates.UpdateAsync(editor, template.Id, template.Name, null, CheckAppliesTo.Workstation)).Success);
        foreach (var wider in new[] { CheckAppliesTo.All, CheckAppliesTo.Server })
        {
            Assert.Equal(ScriptChecks.ClassProblem(template.Name), (await Templates.UpdateAsync(editor, template.Id, template.Name, null, wider)).Problem);
        }

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AutomationTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, false));
        }

        Assert.True((await Templates.UpdateAsync(editor, template.Id, template.Name, null, CheckAppliesTo.All)).Success);
    }

    [Fact]
    public async Task Template_script_check_needs_run_scripts()
    {
        var (endpoint, site, script) = await SetupAsync("SCRIPTCHECK-TPL");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: site);
        var caller = await CallerWithAsync(Permissions.ClientsView, Permissions.MonitoringTemplatesView, Permissions.MonitoringTemplatesEdit);

        var refused = await Templates.SaveCheckAsync(caller, template.Id, null, ScriptCheck(script.Id));
        Assert.False(refused.Success);
        Assert.Equal(ScriptChecks.PermissionProblem, refused.Problem);
        Assert.Empty(await ConfiguredChecksAsync(endpoint.Id));

        // An existing script check: changing it (its script included) and switching it on are refused as well.
        var existing = await Templates.SaveCheckAsync(WebFixtureBase.Admin(), template.Id, null, ScriptCheck(script.Id, enabled: false));
        Assert.True(existing.Success, existing.Problem);
        Assert.Equal(ScriptChecks.PermissionProblem,
            (await Templates.SaveCheckAsync(caller, template.Id, existing.Value, ScriptCheck(script.Id, enabled: true))).Problem);
        Assert.Equal(ScriptChecks.PermissionProblem, (await Templates.SetCheckEnabledAsync(caller, template.Id, existing.Value, true)).Problem);
        Assert.Empty(await ConfiguredChecksAsync(endpoint.Id));

        // A copy would hold new script checks of its own.
        Assert.Equal(ScriptChecks.PermissionProblem, (await Templates.CopyAsync(caller, template.Id, "Copy " + Guid.NewGuid().ToString("N")[..6], null)).Problem);

        // Control: with View scripts and Run scripts the same caller may.
        var runner = await CallerWithAsync(Permissions.ClientsView, Permissions.MonitoringTemplatesView, Permissions.MonitoringTemplatesEdit,
            Permissions.ScriptsView, Permissions.ScriptsRun, Permissions.JobsView);
        var saved = await Templates.SaveCheckAsync(runner, template.Id, null, ScriptCheck(script.Id));
        Assert.True(saved.Success, saved.Problem);
        Assert.Contains(saved.Value.ToString("D"), await ConfiguredChecksAsync(endpoint.Id));
    }

    [Fact]
    public async Task Template_check_of_another_type_and_disabling_a_script_check_need_no_script_permission()
    {
        var (_, site, script) = await SetupAsync("SCRIPTCHECK-OTHER");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: site);
        var caller = await CallerWithAsync(Permissions.ClientsView, Permissions.MonitoringTemplatesView, Permissions.MonitoringTemplatesEdit);

        var existing = await Templates.SaveCheckAsync(WebFixtureBase.Admin(), template.Id, null, ScriptCheck(script.Id));
        Assert.True(existing.Success, existing.Problem);
        Assert.True((await Templates.SetCheckEnabledAsync(caller, template.Id, existing.Value, false)).Success);
        Assert.True((await Templates.DeleteCheckAsync(caller, template.Id, existing.Value)).Success);
    }

    [Fact]
    public async Task Endpoint_script_check_needs_run_scripts()
    {
        var (endpoint, _, script) = await SetupAsync("SCRIPTCHECK-EP");
        var caller = await CallerWithAsync(Permissions.ClientsView, Permissions.ChecksView, Permissions.ChecksEdit);

        var refused = await Checks.SaveEndpointCheckAsync(caller, endpoint.Id, null, ScriptCheck(script.Id));
        Assert.False(refused.Success);
        Assert.Equal(ScriptChecks.PermissionProblem, refused.Problem);
        Assert.Empty(await ConfiguredChecksAsync(endpoint.Id));

        var existing = await Checks.SaveEndpointCheckAsync(WebFixtureBase.Admin(), endpoint.Id, null, ScriptCheck(script.Id, enabled: false));
        Assert.True(existing.Success, existing.Problem);
        Assert.Equal(ScriptChecks.PermissionProblem,
            (await Checks.SaveEndpointCheckAsync(caller, endpoint.Id, existing.Value, ScriptCheck(script.Id, enabled: true))).Problem);
        Assert.Empty(await ConfiguredChecksAsync(endpoint.Id));

        var runner = await CallerWithAsync(Permissions.ClientsView, Permissions.ChecksView, Permissions.ChecksEdit,
            Permissions.ScriptsView, Permissions.ScriptsRun, Permissions.JobsView);
        var saved = await Checks.SaveEndpointCheckAsync(runner, endpoint.Id, null, ScriptCheck(script.Id));
        Assert.True(saved.Success, saved.Problem);
        Assert.Contains(saved.Value.ToString("D"), await ConfiguredChecksAsync(endpoint.Id));
    }

    [Fact]
    public async Task Template_script_check_on_an_endpoint_needs_run_scripts_to_switch_on_or_adjust()
    {
        var (endpoint, site, script) = await SetupAsync("SCRIPTCHECK-ADJ");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: site);
        var check = await Templates.SaveCheckAsync(WebFixtureBase.Admin(), template.Id, null, ScriptCheck(script.Id));
        Assert.True(check.Success, check.Problem);
        Assert.True((await Checks.SetDisabledAsync(WebFixtureBase.Admin(), endpoint.Id, check.Value, true, "#1001: test")).Success);
        var caller = await CallerWithAsync(Permissions.ClientsView, Permissions.ChecksView, Permissions.ChecksEdit);

        Assert.Equal(ScriptChecks.PermissionProblem, (await Checks.SetDisabledAsync(caller, endpoint.Id, check.Value, false)).Problem);
        Assert.Equal(ScriptChecks.PermissionProblem,
            (await Checks.SaveOverrideAsync(caller, endpoint.Id, check.Value, new CheckOverrideInput(60, false, null, null, null, "#1001: test"))).Problem);
        Assert.DoesNotContain(check.Value.ToString("D"), await ConfiguredChecksAsync(endpoint.Id));
    }

    [Fact]
    public async Task Linking_a_template_with_a_script_check_needs_run_scripts()
    {
        var (endpoint, site, script) = await SetupAsync("SCRIPTCHECK-LINK");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync();
        var check = await Templates.SaveCheckAsync(WebFixtureBase.Admin(), template.Id, null, ScriptCheck(script.Id));
        Assert.True(check.Success, check.Problem);
        var plain = await _fixture.Database.CreateMonitoringTemplateAsync();
        var links = _fixture.Services.GetRequiredService<LinkService>();
        var caller = await CallerWithAsync(Permissions.ClientsView, Permissions.LinksEdit, Permissions.ChecksView, Permissions.ChecksEdit,
            Permissions.ClientTemplatesView, Permissions.ClientTemplatesEdit);

        // The client, a site and one endpoint: each new link would run the script on endpoints it did not run on before.
        foreach (var (level, id) in new[] { (LinkLevel.Client, site.ClientId), (LinkLevel.Site, site.Id), (LinkLevel.Endpoint, endpoint.Id) })
        {
            var refused = await links.SetAsync(caller, level, id, new LinksInput(null, null, [template.Id]));
            Assert.False(refused.Success);
            Assert.Contains("holds a script check", refused.Problem);
        }

        Assert.Contains("holds a script check", (await Checks.SetEndpointTemplatesAsync(caller, endpoint.Id, [template.Id])).Problem);
        var clientTemplates = _fixture.Services.GetRequiredService<ClientTemplateService>();
        Assert.Contains("holds a script check", (await clientTemplates.SaveAsync(caller, null, new ClientTemplateInput(
            "Template " + Guid.NewGuid().ToString("N")[..6], null, [new ClientTemplateSiteInput(null, "Monitoring", null, null, [template.Id])]))).Problem);
        Assert.DoesNotContain(check.Value.ToString("D"), await ConfiguredChecksAsync(endpoint.Id));

        // A template without one links as before, and so does one whose script check is off.
        Assert.True((await links.SetAsync(caller, LinkLevel.Site, site.Id, new LinksInput(null, null, [plain.Id]))).Success);
        Assert.True((await Templates.SetCheckEnabledAsync(WebFixtureBase.Admin(), template.Id, check.Value, false)).Success);
        Assert.True((await Checks.SetEndpointTemplatesAsync(caller, endpoint.Id, [template.Id])).Success);
        Assert.True((await Templates.SetCheckEnabledAsync(WebFixtureBase.Admin(), template.Id, check.Value, true)).Success);

        // Removing a link stays allowed.
        Assert.True((await Checks.SetEndpointTemplatesAsync(caller, endpoint.Id, [])).Success);

        // Control: with View scripts and Run scripts the same link is made.
        var runner = await CallerWithAsync(Permissions.ClientsView, Permissions.LinksEdit, Permissions.ScriptsView, Permissions.ScriptsRun, Permissions.JobsView);
        var linked = await links.SetAsync(runner, LinkLevel.Site, site.Id, new LinksInput(null, null, [plain.Id, template.Id]));
        Assert.True(linked.Success, linked.Problem);
        Assert.Contains(check.Value.ToString("D"), await ConfiguredChecksAsync(endpoint.Id));
    }
}
