using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Components.Shared;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Tasks in web (0.6.0): a task runs a library script of its own client or a global one, is linked within its client, and a
/// global one is changed only by a user with access to everything it is linked to. Run now starts a job per managed endpoint
/// as the user who pressed it, skips one that cannot run the script, and the export of a run keeps output a spreadsheet would
/// read as a formula as text. A script a task runs cannot be deleted. A step of the last run on an endpoint can be run again by a user
/// who may run it (0.9.0), and the Tasks tab shows the steps that did not run and the alert of the task.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class TaskServiceTests
{
    private readonly WebFixture _fixture;

    public TaskServiceTests(WebFixture fixture) => _fixture = fixture;

    private TaskService Tasks => _fixture.Services.GetRequiredService<TaskService>();

    private TaskInput Input(Guid scriptId, Guid? clientId = null, string? name = null) => new(
        name ?? "Inventory " + Guid.NewGuid().ToString("N")[..6], null, clientId, [TaskStepInput.Script(scriptId)], CheckAppliesTo.All, true,
        TaskScheduleKind.Daily, "Europe/Brussels", DateOnly.FromDateTime(_fixture.Database.Time.GetUtcNow().UtcDateTime), 120, null, 1,
        WeekDays.None, 1, null, [], false, 10, true, TaskOverlap.Skip, true, AlertSeverity.Warning);

    /// <summary>What the workers do with a waiting target of a run: write the job of the task's first step and point the target at it.</summary>
    private async Task<Job> StartFirstStepAsync(Guid taskId, Guid endpointId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var target = await db.AutomationTaskRunTargets.SingleAsync(t => t.AutomationTaskId == taskId && t.EndpointId == endpointId);
        var step = await db.AutomationTaskSteps.OrderBy(s => s.Position).FirstAsync(s => s.AutomationTaskId == taskId);
        var version = await db.ScriptVersions.SingleAsync(v => v.ScriptId == step.ScriptId);
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = target.ClientId, EndpointId = endpointId, BatchId = target.RunId, Type = JobType.Script, ScriptId = step.ScriptId,
            ScriptVersionId = version.Id, ScriptName = "Inventory", ScriptVersionNumber = 1, Language = ScriptLanguage.PowerShell, ScriptSha256 = version.Sha256,
            TimeoutSeconds = 600, MaxOutputBytes = 1024 * 1024, TaskId = taskId, TaskRunId = target.RunId, TaskStepId = step.Id, CreatedAt = now,
            ValidUntil = now.AddHours(1), InitiatedByUserId = AutomationTasks.AutomaticInitiator, InitiatedByName = "Test user"
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        target.State = TaskTargetState.Started;
        target.JobId = job.Id;
        await db.SaveChangesAsync();
        return job;
    }

    [Fact]
    public async Task Run_now_writes_a_run_by_the_user_with_a_waiting_endpoint_per_managed_endpoint_and_skips_one_that_cannot_run_the_task()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var windows = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-RUNNOW");
        var linux = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "LNX-RUNNOW");
        var free = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.AgentOnly, "WS-FREE");
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == linux.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "linux"));
        }

        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var technician = WebFixture.Technician();
        var created = await Tasks.SaveAsync(technician, null, Input(script.Id));
        Assert.True(created.Success, created.Problem);
        Assert.True((await Tasks.LinkAsync(technician, created.Value, LinkLevel.Site, site.Id)).Success);

        var result = await Tasks.RunNowAsync(technician, created.Value);

        Assert.True(result.Success, result.Problem);
        Assert.Equal(1, result.Value!.Created);
        Assert.Equal("LNX-RUNNOW", Assert.Single(result.Value.Skipped).Hostname);
        await using var check = _fixture.Database.DbFactory.CreateSystem();
        // The workers write the job of every step; the run names the user, whom fleeto-signer checks for every step.
        Assert.False(await check.Jobs.AnyAsync(j => j.TaskId == created.Value));
        var run = await check.AutomationTaskRuns.SingleAsync(r => r.AutomationTaskId == created.Value);
        Assert.Equal((TaskTrigger.Manual, (Guid?)technician.UserId), (run.Trigger, run.InitiatedByUserId));
        var waiting = await check.AutomationTaskRunTargets.SingleAsync(t => t.RunId == run.Id && t.EndpointId == windows.Id);
        Assert.Equal(TaskTargetState.Pending, waiting.State);
        Assert.False(await check.AutomationTaskRunTargets.AnyAsync(t => t.RunId == run.Id && t.EndpointId == free.Id));

        var targets = await Tasks.GetRunAsync(technician, run.Id);
        Assert.Equal(["LNX-RUNNOW", "WS-RUNNOW"], targets.Select(t => t.Hostname).ToArray());
        Assert.Equal(("Could not start", "Waiting"), (TaskService.StateText(targets[0]), TaskService.StateText(targets[1])));
    }

    [Fact]
    public async Task The_tasks_tab_of_an_endpoint_lists_the_tasks_that_apply_to_it_and_its_runs()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var otherSite = await _fixture.Database.CreateSiteAsync(client.Id, "Other");
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-TASKTAB");
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var admin = WebFixture.Admin();

        var inventory = await Tasks.SaveAsync(admin, null, Input(script.Id, name: "Inventory tab"));
        await Tasks.LinkAsync(admin, inventory.Value, LinkLevel.Client, client.Id);
        await Tasks.LinkAsync(admin, inventory.Value, LinkLevel.Endpoint, endpoint.Id);
        var servers = await Tasks.SaveAsync(admin, null, Input(script.Id, name: "Servers only tab") with { AppliesTo = CheckAppliesTo.Server });
        await Tasks.LinkAsync(admin, servers.Value, LinkLevel.Site, site.Id);
        var elsewhere = await Tasks.SaveAsync(admin, null, Input(script.Id, name: "Other site tab"));
        await Tasks.LinkAsync(admin, elsewhere.Value, LinkLevel.Site, otherSite.Id);
        var run = await Tasks.RunNowAsync(admin, inventory.Value);
        Assert.True(run.Success, run.Problem);
        await StartFirstStepAsync(inventory.Value, endpoint.Id);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.TaskId == inventory.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Refused).SetProperty(j => j.RefusalReason, "Script approval is required."));
        }

        var view = await Tasks.GetForEndpointAsync(WebFixture.Technician(), endpoint.Id);

        var task = Assert.Single(view!.Tasks);
        Assert.Equal("Inventory tab", task.Name);
        Assert.Equal([LinkLevel.Client, LinkLevel.Endpoint], task.LinkedThrough);
        Assert.Null(task.Problem);
        Assert.NotNull(task.LastRun);
        var history = Assert.Single(view.History);
        Assert.Equal((TaskTrigger.Manual, "Refused", "Script approval is required."), (history.Trigger, TaskService.StateText(history.Target), history.Target.Problem));
        Assert.NotNull(history.Target.JobId);

        var otherClient = await _fixture.Database.CreateClientAsync();
        var limited = WebFixture.CallerWith(new RestrictedClientScope([otherClient.Id]), FleetoRoles.Technician);
        Assert.Null(await Tasks.GetForEndpointAsync(limited, endpoint.Id));
    }

    [Fact]
    public async Task A_task_stays_within_its_client_and_a_global_task_runs_only_a_global_script()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var other = await _fixture.Database.CreateClientAsync();
        var otherSite = await _fixture.Database.CreateSiteAsync(other.Id);
        var (_, clientScript, _) = await _fixture.Database.CreateTaskAsync(clientId: client.Id);
        var admin = WebFixture.Admin();

        var global = await Tasks.SaveAsync(admin, null, Input(clientScript.Id));
        Assert.False(global.Success);
        Assert.Contains("for every client can only run a script for every client", global.Problem);

        var own = await Tasks.SaveAsync(admin, null, Input(clientScript.Id, client.Id));
        Assert.True(own.Success, own.Problem);
        var link = await Tasks.LinkAsync(admin, own.Value, LinkLevel.Site, otherSite.Id);
        Assert.False(link.Success);
        Assert.Contains("only be linked within that client", link.Problem);
    }

    [Fact]
    public async Task A_user_limited_to_one_client_links_a_global_task_there_but_cannot_change_one_used_elsewhere()
    {
        var mine = await _fixture.Database.CreateClientAsync();
        var theirs = await _fixture.Database.CreateClientAsync();
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var admin = WebFixture.Admin();
        var task = await Tasks.SaveAsync(admin, null, Input(script.Id));
        Assert.True((await Tasks.LinkAsync(admin, task.Value, LinkLevel.Client, theirs.Id)).Success);

        var limited = WebFixture.CallerWith(new RestrictedClientScope([mine.Id]), FleetoRoles.Technician);
        Assert.True((await Tasks.LinkAsync(limited, task.Value, LinkLevel.Client, mine.Id)).Success);

        var change = await Tasks.SaveAsync(limited, task.Value, Input(script.Id, name: "Changed"));
        Assert.False(change.Success);
        Assert.Contains("also used where your groups give you no access", change.Problem);

        var detail = await Tasks.GetAsync(limited, task.Value);
        Assert.Equal(mine.Id, Assert.Single(detail!.Links).ClientId);
    }

    [Fact]
    public async Task Read_only_users_see_tasks_but_cannot_create_link_or_run_them()
    {
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var readOnly = WebFixture.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);

        Assert.Equal(ServiceResult.ForbiddenProblem, (await Tasks.SaveAsync(readOnly, null, Input(script.Id))).Problem);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Tasks.RunNowAsync(readOnly, Guid.NewGuid())).Problem);
        Assert.NotNull(await Tasks.ListAsync(readOnly));
    }

    [Fact]
    public async Task The_export_of_a_run_keeps_output_that_looks_like_a_formula_as_text()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-EXPORT");
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var admin = WebFixture.Admin();
        var task = await Tasks.SaveAsync(admin, null, Input(script.Id));
        await Tasks.LinkAsync(admin, task.Value, LinkLevel.Site, site.Id);
        var run = await Tasks.RunNowAsync(admin, task.Value);
        Assert.True(run.Success, run.Problem);
        var job = await StartFirstStepAsync(task.Value, endpoint.Id);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.JobOutputChunks.Add(new JobOutputChunk
            {
                JobId = job.Id, ClientId = client.Id, Stream = JobStream.Stdout, Sequence = 0, Data = Encoding.UTF8.GetBytes("=HYPERLINK(\"x\")\nserial \"ABC\""),
                ReceivedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var export = await Tasks.ExportRunAsync(admin, run.Value!.BatchId);

        Assert.NotNull(export);
        Assert.EndsWith(".csv", export.Value.FileName);
        Assert.Contains("\"WS-EXPORT\"", export.Value.Csv);
        Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\nserial \"\"ABC\"\"\"", export.Value.Csv);
    }

    [Fact]
    public async Task A_task_linked_to_a_monitoring_template_shows_on_the_endpoints_that_get_it()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-TEMPLATETAB");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: site);
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var admin = WebFixture.Admin();
        var task = await Tasks.SaveAsync(admin, null, Input(script.Id, name: "Through template"));

        Assert.Contains(await Tasks.GetTemplateChoicesAsync(admin, task.Value), t => t.Id == template.Id);
        var linked = await Tasks.LinkTemplateAsync(admin, task.Value, template.Id);

        Assert.True(linked.Success, linked.Problem);
        Assert.Equal(template.Id, Assert.Single((await Tasks.GetAsync(admin, task.Value))!.Templates).Id);
        Assert.DoesNotContain(await Tasks.GetTemplateChoicesAsync(admin, task.Value), t => t.Id == template.Id);
        Assert.Equal(task.Value, Assert.Single(await Tasks.ListAsync(admin, template.Id)).Id);
        Assert.DoesNotContain(await Tasks.GetTaskChoicesForTemplateAsync(admin, template.Id), t => t.Id == task.Value);
        var item = Assert.Single((await Tasks.GetForEndpointAsync(admin, endpoint.Id))!.Tasks, t => t.Id == task.Value);
        Assert.Equal([template.Name], item.LinkedTemplates);
        Assert.Empty(item.LinkedThrough);

        Assert.True((await Tasks.UnlinkTemplateAsync(admin, task.Value, template.Id)).Success);
        Assert.DoesNotContain((await Tasks.GetForEndpointAsync(admin, endpoint.Id))!.Tasks, t => t.Id == task.Value);
    }

    [Fact]
    public async Task Linking_a_task_to_a_monitoring_template_needs_access_to_everywhere_the_template_is_used()
    {
        var mine = await _fixture.Database.CreateClientAsync();
        var theirs = await _fixture.Database.CreateClientAsync();
        var theirSite = await _fixture.Database.CreateSiteAsync(theirs.Id);
        var shared = await _fixture.Database.CreateMonitoringTemplateAsync(linkSite: theirSite);
        var theirTemplate = await _fixture.Database.CreateMonitoringTemplateAsync(theirs.Id);
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var admin = WebFixture.Admin();
        var mineTask = await Tasks.SaveAsync(admin, null, Input(script.Id, mine.Id));
        var limited = WebFixture.CallerWith(new RestrictedClientScope([mine.Id]), FleetoRoles.Technician);

        var usedElsewhere = await Tasks.LinkTemplateAsync(limited, mineTask.Value, shared.Id);
        Assert.False(usedElsewhere.Success);
        Assert.Contains("also used where your groups give you no access", usedElsewhere.Problem);

        var otherClient = await Tasks.LinkTemplateAsync(admin, mineTask.Value, theirTemplate.Id);
        Assert.False(otherClient.Success);
        Assert.Contains("monitoring template of that client or one for every client", otherClient.Problem);

        var readOnly = WebFixture.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Tasks.LinkTemplateAsync(readOnly, mineTask.Value, shared.Id)).Problem);

        // A global task linked to a template used at another client is used there too: the limited user cannot change it.
        var global = await Tasks.SaveAsync(admin, null, Input(script.Id));
        Assert.True((await Tasks.LinkTemplateAsync(admin, global.Value, shared.Id)).Success);
        var change = await Tasks.SaveAsync(limited, global.Value, Input(script.Id, name: "Changed through template"));
        Assert.False(change.Success);
        Assert.Contains("also used where your groups give you no access", change.Problem);
    }

    [Fact]
    public async Task The_tasks_tab_offers_the_global_tasks_and_those_of_the_endpoints_client_that_are_not_linked_to_it_yet()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var other = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-CHOICES");
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var (_, otherScript, _) = await _fixture.Database.CreateTaskAsync(clientId: other.Id);
        var admin = WebFixture.Admin();
        var global = await Tasks.SaveAsync(admin, null, Input(script.Id, name: "Global choice"));
        var own = await Tasks.SaveAsync(admin, null, Input(script.Id, client.Id, "Own choice"));
        var foreign = await Tasks.SaveAsync(admin, null, Input(otherScript.Id, other.Id, "Foreign choice"));
        Assert.True((await Tasks.LinkAsync(admin, own.Value, LinkLevel.Endpoint, endpoint.Id)).Success);

        var choices = (await Tasks.GetEndpointTaskChoicesAsync(WebFixture.Technician(), endpoint.Id)).Select(t => t.Id).ToList();

        Assert.Contains(global.Value, choices);
        Assert.DoesNotContain(own.Value, choices);
        Assert.DoesNotContain(foreign.Value, choices);
        var item = Assert.Single((await Tasks.GetForEndpointAsync(admin, endpoint.Id))!.Tasks);
        Assert.True(item.LinkedToEndpoint);
    }

    [Fact]
    public async Task Saving_steps_keeps_their_ids_in_a_new_order_and_the_task_keeps_its_first_script()
    {
        var (_, first, _) = await _fixture.Database.CreateTaskAsync();
        var (_, second, _) = await _fixture.Database.CreateTaskAsync();
        var admin = WebFixture.Admin();
        var input = Input(first.Id) with { Steps = [TaskStepInput.Script(first.Id), TaskStepInput.Restart(20), TaskStepInput.Script(second.Id) with { ContinueOnFailure = true }] };

        var created = await Tasks.SaveAsync(admin, null, input);

        Assert.True(created.Success, created.Problem);
        var detail = (await Tasks.GetAsync(admin, created.Value))!;
        Assert.Equal([TaskStepKind.Script, TaskStepKind.Restart, TaskStepKind.Script], detail.Steps.Select(s => s.Kind));
        Assert.True(detail.Steps[2].ContinueOnFailure);
        Assert.Equal(20, detail.Steps[1].RestartWaitMinutes);

        // The second script first, the restart removed: the steps keep their ids, so a run in progress follows them.
        var steps = detail.Input.Steps;
        var changed = await Tasks.SaveAsync(admin, created.Value, detail.Input with { Steps = [steps[2], steps[0]] });

        Assert.True(changed.Success, changed.Problem);
        var after = (await Tasks.GetAsync(admin, created.Value))!;
        Assert.Equal([steps[2].Id, steps[0].Id], after.Steps.Select(s => (Guid?)s.Id));
        Assert.Equal([1, 2], after.Steps.Select(s => s.Position));
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(second.Id, (await db.AutomationTasks.SingleAsync(t => t.Id == created.Value)).ScriptId);
    }

    [Fact]
    public async Task A_restart_step_needs_the_permission_to_restart_endpoints_and_a_task_needs_a_script()
    {
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var technician = WebFixture.Technician();
        var withoutRestart = new Caller(Guid.NewGuid(), "Test user", "test@example.com", [FleetoRoles.Technician], SystemClientScope.Instance, "127.0.0.1",
            Granted: BuiltInRoles.TechnicianPermissions.Where(p => p != Permissions.EndpointsRestart).ToHashSet());
        var input = Input(script.Id) with { Steps = [TaskStepInput.Script(script.Id), TaskStepInput.Restart()] };

        var refused = await Tasks.SaveAsync(withoutRestart, null, input);
        Assert.False(refused.Success);
        Assert.Contains("Restart endpoints", refused.Problem);

        Assert.True((await Tasks.SaveAsync(technician, null, input)).Success);

        var restartOnly = await Tasks.SaveAsync(technician, null, Input(script.Id) with { Steps = [TaskStepInput.Restart()] });
        Assert.False(restartOnly.Success);
        Assert.Contains("A restart alone is not a task", restartOnly.Problem);
    }

    /// <summary>Switching a task on or linking it makes it run, like Run now.</summary>
    [Fact]
    public async Task Switching_on_or_linking_a_task_with_a_restart_step_needs_the_permission_to_restart_endpoints()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-RESTARTLINK");
        var template = await _fixture.Database.CreateMonitoringTemplateAsync();
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var technician = WebFixture.Technician();
        var withoutRestart = new Caller(Guid.NewGuid(), "Test user", "test@example.com", [FleetoRoles.Technician], SystemClientScope.Instance, "127.0.0.1",
            Granted: BuiltInRoles.TechnicianPermissions.Where(p => p != Permissions.EndpointsRestart).ToHashSet());
        var restart = (await Tasks.SaveAsync(technician, null,
            Input(script.Id) with { Steps = [TaskStepInput.Script(script.Id), TaskStepInput.Restart()] })).Value;
        var plain = (await Tasks.SaveAsync(technician, null, Input(script.Id))).Value;

        Assert.True((await Tasks.SetEnabledAsync(withoutRestart, restart, false)).Success);
        foreach (var attempt in new[]
                 {
                     await Tasks.SetEnabledAsync(withoutRestart, restart, true),
                     await Tasks.LinkTemplateAsync(withoutRestart, restart, template.Id),
                     await Tasks.LinkAsync(withoutRestart, restart, LinkLevel.Client, client.Id),
                     await Tasks.LinkAsync(withoutRestart, restart, LinkLevel.Site, site.Id),
                     await Tasks.LinkAsync(withoutRestart, restart, LinkLevel.Endpoint, endpoint.Id)
                 })
        {
            Assert.Contains("Restart endpoints", attempt.Problem);
        }

        Assert.True((await Tasks.LinkAsync(withoutRestart, plain, LinkLevel.Site, site.Id)).Success);
        Assert.True((await Tasks.LinkAsync(technician, restart, LinkLevel.Site, site.Id)).Success);
        Assert.True((await Tasks.SetEnabledAsync(technician, restart, true)).Success);
        // Taking it away runs nothing.
        Assert.True((await Tasks.UnlinkAsync(withoutRestart, restart, LinkLevel.Site, site.Id)).Success);
    }

    [Fact]
    public async Task The_export_of_a_run_has_a_row_per_endpoint_and_step()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-STEPEXPORT");
        var (_, first, _) = await _fixture.Database.CreateTaskAsync();
        var (_, second, secondVersion) = await _fixture.Database.CreateTaskAsync();
        var admin = WebFixture.Admin();
        var task = await Tasks.SaveAsync(admin, null, Input(first.Id) with { Steps = [TaskStepInput.Script(first.Id), TaskStepInput.Script(second.Id)] });
        await Tasks.LinkAsync(admin, task.Value, LinkLevel.Site, site.Id);
        var run = await Tasks.RunNowAsync(admin, task.Value);
        var firstJob = await StartFirstStepAsync(task.Value, endpoint.Id);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.Id == firstJob.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Succeeded).SetProperty(j => j.Signature, new byte[64]));
            var step = await db.AutomationTaskSteps.SingleAsync(s => s.AutomationTaskId == task.Value && s.Position == 2);
            var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
            db.Jobs.Add(new Job
            {
                Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, BatchId = firstJob.BatchId, Type = JobType.Script, ScriptId = second.Id,
                ScriptVersionId = secondVersion.Id, ScriptName = second.Name, ScriptVersionNumber = 1, Language = ScriptLanguage.PowerShell,
                ScriptSha256 = secondVersion.Sha256, TimeoutSeconds = 600, MaxOutputBytes = 1024, TaskId = task.Value, TaskRunId = firstJob.TaskRunId,
                TaskStepId = step.Id, CreatedAt = now.AddSeconds(1), ValidUntil = now.AddHours(1), InitiatedByUserId = AutomationTasks.AutomaticInitiator,
                InitiatedByName = "Test user"
            });
            await db.SaveChangesAsync();
        }

        var export = await Tasks.ExportRunAsync(admin, run.Value!.BatchId);
        var lines = export!.Value.Csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.Contains("\"Queued step 2 of 2\"", lines[1]);
        Assert.Contains("\"1\"", lines[1]);
        Assert.Contains($"\"{second.Name}\"", lines[2]);
    }

    [Fact]
    public async Task A_script_that_a_task_runs_cannot_be_deleted()
    {
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();

        var result = await _fixture.Services.GetRequiredService<ScriptService>().DeleteAsync(WebFixture.Admin(), script.Id);

        Assert.False(result.Success);
        Assert.Contains("A task runs this script", result.Problem);
    }

    [Fact]
    public void A_run_and_its_steps_say_what_the_exit_codes_of_their_scripts_meant()
    {
        TaskRunStepItem Step(int position, JobState state, int? code, ExitStatus? status, bool passed) =>
            new(Guid.NewGuid(), position, "Script", TaskStepKind.Script, state, JobResult.Exited, code, passed, null, null, null, string.Empty, 0, status);

        Assert.Equal("Warning (exit code 1)", TaskService.StepStateText(Step(1, JobState.Succeeded, 1, ExitStatus.Warning, true)));
        Assert.Equal("Info (exit code 4)", TaskService.StepStateText(Step(1, JobState.Succeeded, 4, ExitStatus.Info, true)));
        Assert.Equal("Succeeded", TaskService.StepStateText(Step(1, JobState.Succeeded, 0, ExitStatus.Success, true)));
        Assert.Equal("Succeeded (exit code 7)", TaskService.StepStateText(Step(1, JobState.Succeeded, 7, ExitStatus.Success, true)));
        Assert.Equal("Failed (exit code 3)", TaskService.StepStateText(Step(1, JobState.Failed, 3, ExitStatus.Error, false)));
        // A job that ended before exit code rules, with a code its step counted as success (alpha.23).
        Assert.Equal("Succeeded (exit code 3)", TaskService.StepStateText(Step(1, JobState.Failed, 3, null, true)));

        var target = new TaskRunTargetItem(Guid.NewGuid(), "SRV-01", TaskTargetState.Started, DateTime.UtcNow, null, null, JobState.Succeeded, 0, null, null,
            null, string.Empty, 0, JobResult.Exited, TaskTargetOutcome.Succeeded, DateTime.UtcNow, HasWarning: true)
        {
            Steps = [Step(1, JobState.Succeeded, 1, ExitStatus.Warning, true), Step(2, JobState.Succeeded, 0, ExitStatus.Success, true)], StepCount = 2
        };
        Assert.Equal("Succeeded with warnings", TaskService.StateText(target));
        Assert.Equal(StatusKind.Warning, Ui.TaskStateKind(target));
        Assert.Equal("Succeeded", TaskService.StateText(target with { HasWarning = false }));
        Assert.Equal((StatusKind.Info, "Info"), (Ui.JobStateKind(JobState.Succeeded, ExitStatus.Info), Ui.JobStateLabel(JobState.Succeeded, JobResult.Exited, ExitStatus.Info)));
        Assert.Equal((StatusKind.Warning, "Warning"),
            (Ui.JobStateKind(JobState.Succeeded, ExitStatus.Warning), Ui.JobStateLabel(JobState.Succeeded, JobResult.Exited, ExitStatus.Warning)));
        Assert.Equal((StatusKind.Error, "Failed"), (Ui.JobStateKind(JobState.Failed, ExitStatus.Error), Ui.JobStateLabel(JobState.Failed, JobResult.Exited, ExitStatus.Error)));
    }

    [Fact]
    public async Task A_step_of_the_last_run_on_an_endpoint_runs_again_for_a_user_who_may_and_the_tasks_tab_shows_it_with_the_alert()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-RETRY");
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var technician = WebFixture.Technician();
        var created = await Tasks.SaveAsync(technician, null, Input(script.Id) with { Steps = [TaskStepInput.Script(script.Id), TaskStepInput.Script(script.Id)] });
        Assert.True(created.Success, created.Problem);
        Assert.True((await Tasks.LinkAsync(technician, created.Value, LinkLevel.Site, site.Id)).Success);
        Assert.True((await Tasks.RunNowAsync(technician, created.Value, [endpoint.Id])).Success);
        var job = await StartFirstStepAsync(created.Value, endpoint.Id);
        Guid runId;
        IReadOnlyList<AutomationTaskStep> steps;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            steps = await db.AutomationTaskSteps.AsNoTracking().Where(s => s.AutomationTaskId == created.Value).OrderBy(s => s.Position).ToListAsync();
            runId = (await db.AutomationTaskRunTargets.SingleAsync(t => t.AutomationTaskId == created.Value)).RunId;
        }

        // The first step still runs.
        var busy = await Tasks.RetryStepAsync(technician, runId, endpoint.Id, steps[0].Id);
        Assert.False(busy.Success);
        Assert.Contains("still busy", busy.Problem);

        // It failed and stopped the run, which opened an alert.
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(u => u.SetProperty(j => j.Signature, new byte[64])
                .SetProperty(j => j.State, JobState.Failed).SetProperty(j => j.Result, JobResult.Exited).SetProperty(j => j.ExitCode, 1)
                .SetProperty(j => j.ExitStatus, ExitStatus.Error).SetProperty(j => j.CompletedAt, now));
            await db.AutomationTaskRunTargets.Where(t => t.RunId == runId).ExecuteUpdateAsync(u => u.SetProperty(t => t.FinishedAt, now)
                .SetProperty(t => t.Outcome, TaskTargetOutcome.Failed).SetProperty(t => t.OutcomeHandledAt, now));
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, Kind = AlertKind.Task, Target = created.Value.ToString(),
                Severity = AlertSeverity.Warning, State = AlertState.Open, Title = "Task failed", Detail = string.Empty, OpenedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var readOnly = WebFixture.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Tasks.RetryStepAsync(readOnly, runId, endpoint.Id, steps[0].Id)).Problem);
        var otherClient = await _fixture.Database.CreateClientAsync();
        var limited = WebFixture.CallerWith(new RestrictedClientScope([otherClient.Id]), FleetoRoles.Technician);
        Assert.False((await Tasks.RetryStepAsync(limited, runId, endpoint.Id, steps[0].Id)).Success);

        var view = await Tasks.GetForEndpointAsync(technician, endpoint.Id);
        var last = Assert.Single(view!.Tasks).LastRun!;
        Assert.Equal(steps[1].Id, Assert.Single(last.Target.NotRun).StepId);
        Assert.Equal(steps[0].Id, Assert.Single(last.Target.Steps).StepId);
        Assert.Equal(AlertKind.Task, view.Alerts[created.Value].Kind);
        Assert.Equal(AlertState.Open, view.AlertOf(last)!.Alert.State);

        // Resolved by hand, the failed run keeps saying so, with who resolved it and why.
        var alertId = view.Alerts[created.Value].Id;
        Assert.True((await _fixture.Services.GetRequiredService<AlertService>().ResolveAsync(technician, alertId, "Updated by hand")).Success);
        var resolvedView = await Tasks.GetForEndpointAsync(technician, endpoint.Id);
        Assert.Empty(resolvedView!.Alerts);
        var resolved = resolvedView.AlertOf(resolvedView.Tasks[0].LastRun!)!;
        Assert.Equal((alertId, AlertState.Resolved, technician.Name, "Updated by hand"), (resolved.Alert.Id, resolved.Alert.State, resolved.ResolvedBy, resolved.Comment));
        Assert.Same(resolved, resolvedView.AlertOf(Assert.Single(resolvedView.History)));

        var retried = await Tasks.RetryStepAsync(technician, runId, endpoint.Id, steps[1].Id);
        Assert.True(retried.Success, retried.Problem);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var retry = await db.AutomationTaskStepRetries.AsNoTracking().SingleAsync(r => r.RunId == runId);
            Assert.Equal((steps[1].Id, technician.UserId, (Guid?)null), (retry.TaskStepId, retry.RequestedByUserId, retry.JobId));
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == Core.Interfaces.AuditActions.TaskStepRetried && a.TargetId == created.Value.ToString()));
        }

        // One at a time: the workers have not handled the first one yet.
        var twice = await Tasks.RetryStepAsync(technician, runId, endpoint.Id, steps[0].Id);
        Assert.False(twice.Success);
        Assert.True((await Tasks.GetForEndpointAsync(technician, endpoint.Id))!.Tasks[0].LastRun!.Target.Retrying);

        // An endpoint switched to agent-only runs nothing.
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AutomationTaskStepRetries.Where(r => r.RunId == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.HandledAt, now).SetProperty(r => r.FinishedAt, now));
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(u => u.SetProperty(e => e.Tier, EndpointTier.AgentOnly));
        }

        Assert.False((await Tasks.RetryStepAsync(technician, runId, endpoint.Id, steps[0].Id)).Success);
    }

    [Fact]
    public async Task A_step_that_passed_in_the_last_run_can_run_again_on_its_own()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "WS-RERUN");
        var (_, script, _) = await _fixture.Database.CreateTaskAsync();
        var technician = WebFixture.Technician();
        var created = await Tasks.SaveAsync(technician, null, Input(script.Id) with { Steps = [TaskStepInput.Script(script.Id), TaskStepInput.Script(script.Id)] });
        Assert.True(created.Success, created.Problem);
        Assert.True((await Tasks.LinkAsync(technician, created.Value, LinkLevel.Site, site.Id)).Success);
        Assert.True((await Tasks.RunNowAsync(technician, created.Value, [endpoint.Id])).Success);
        var job = await StartFirstStepAsync(created.Value, endpoint.Id);
        Guid runId;
        Guid firstStep;
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            firstStep = (await db.AutomationTaskSteps.AsNoTracking().Where(s => s.AutomationTaskId == created.Value).OrderBy(s => s.Position).FirstAsync()).Id;
            runId = (await db.AutomationTaskRunTargets.SingleAsync(t => t.AutomationTaskId == created.Value)).RunId;
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(u => u.SetProperty(j => j.Signature, new byte[64])
                .SetProperty(j => j.State, JobState.Succeeded).SetProperty(j => j.Result, JobResult.Exited).SetProperty(j => j.ExitCode, 0)
                .SetProperty(j => j.ExitStatus, ExitStatus.Success).SetProperty(j => j.CompletedAt, now));
            await db.AutomationTaskRunTargets.Where(t => t.RunId == runId).ExecuteUpdateAsync(u => u.SetProperty(t => t.FinishedAt, now)
                .SetProperty(t => t.Outcome, TaskTargetOutcome.Succeeded).SetProperty(t => t.OutcomeHandledAt, now));
        }

        var view = await Tasks.GetForEndpointAsync(technician, endpoint.Id);
        Assert.True(Assert.Single(view!.Tasks[0].LastRun!.Target.Steps).Passed);

        var retried = await Tasks.RetryStepAsync(technician, runId, endpoint.Id, firstStep);

        Assert.True(retried.Success, retried.Problem);
        await using var check = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(firstStep, (await check.AutomationTaskStepRetries.AsNoTracking().SingleAsync(r => r.RunId == runId)).TaskStepId);
    }

    [Fact]
    public void A_run_shows_the_alert_it_opened_or_kept_open_and_never_one_of_another_run()
    {
        var taskId = Guid.NewGuid();
        var start = new DateTime(2026, 11, 17, 18, 5, 0, DateTimeKind.Utc);

        EndpointTaskRunItem Run(DateTime? finished, TaskTargetOutcome outcome, Guid? task = null, bool warning = false) =>
            new(Guid.NewGuid(), task ?? taskId, "Update", TaskTrigger.Schedule, "Schedule", null, start,
                new TaskRunTargetItem(Guid.NewGuid(), "WS-SQL-00", TaskTargetState.Started, start, null, null, JobState.Failed, 1, null, start, finished,
                    string.Empty, 0, JobResult.Exited, outcome, finished, warning));

        TaskRunAlert Alert(DateTime opened, DateTime? resolved) => new(new AlertView(Guid.NewGuid(), Guid.NewGuid(), "WS-SQL-00", Guid.NewGuid(), "AMX",
            AlertKind.Task, AlertSeverity.Warning, resolved is null ? AlertState.Open : AlertState.Resolved, "Task failed", string.Empty, opened, opened, null,
            resolved, resolved is null ? null : "Resolved manually by Christiaan", null, null, taskId.ToString()), resolved is null ? null : "Christiaan", "Done by hand");

        // The first failure opened the alert in the same pass; a second one kept it open; a user resolved it the next morning.
        var first = Alert(start.AddMinutes(1), start.AddHours(13));
        // A new failure after that opened a new one.
        var second = Alert(start.AddDays(1), null);
        TaskRunAlert[] alerts = [first, second];

        Assert.Same(first, TaskService.AlertOfRun(alerts, Run(start.AddMinutes(1), TaskTargetOutcome.Failed)));
        Assert.Same(first, TaskService.AlertOfRun(alerts, Run(start.AddHours(2), TaskTargetOutcome.Failed)));
        Assert.Same(second, TaskService.AlertOfRun(alerts, Run(start.AddDays(1), TaskTargetOutcome.Failed)));
        Assert.Same(first, TaskService.AlertOfRun(alerts, Run(start.AddHours(3), TaskTargetOutcome.Succeeded, warning: true)));
        // Before the alert, a run that succeeded, one still busy, or a run of another task: none.
        Assert.Null(TaskService.AlertOfRun(alerts, Run(start, TaskTargetOutcome.Failed)));
        Assert.Null(TaskService.AlertOfRun(alerts, Run(start.AddHours(13), TaskTargetOutcome.Succeeded)));
        Assert.Null(TaskService.AlertOfRun(alerts, Run(null, TaskTargetOutcome.Failed)));
        Assert.Null(TaskService.AlertOfRun(alerts, Run(start.AddHours(2), TaskTargetOutcome.Failed, Guid.NewGuid())));
    }
}
