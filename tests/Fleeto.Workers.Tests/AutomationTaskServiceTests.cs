using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Hosting;
using Fleeto.Testing;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Tasks in the workers (0.6.0), with the production grants and database rules of the workers role: a task starts runs on its
/// schedule, for an alert of one of its checks and when an endpoint becomes managed, never for what happened before the task
/// existed; a run writes a job without a user and its signing request for every endpoint it applies to, skips one where the
/// previous job still runs or the script cannot run, and a failed job opens an alert of kind Task that the next successful one
/// resolves.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class AutomationTaskServiceTests : IAsyncLifetime
{
    private readonly WorkersFixture _fixture;
    private NpgsqlDataSource? _workersSource;
    private IFleetoDbContextFactory _workers = null!;

    public AutomationTaskServiceTests(WorkersFixture fixture) => _fixture = fixture;

    private DateTime Now => _fixture.Now;

    public async Task InitializeAsync()
    {
        await using (var command = _fixture.Db.DataSource.CreateCommand(string.Join('\n', DatabaseRoles.Application.Select(r =>
                         $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;"))))
        {
            await command.ExecuteNonQueryAsync();
        }

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Database.ExecuteSqlRawAsync(DatabaseGrants.BuildSql());
        }

        // The superuser connects and every session runs as the workers role: the same privileges and rules as production.
        var builder = new NpgsqlConnectionStringBuilder(_fixture.Db.ConnectionString) { Options = "-c role=" + DatabaseRoles.Workers };
        _workersSource = new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
        _workers = new FleetoDbContextFactory(FleetoDbContextFactory.BuildOptions(_workersSource));
        await _fixture.Db.LoadTestLicenseAsync(1000);
    }

    public async Task DisposeAsync()
    {
        if (_workersSource is not null)
        {
            await _workersSource.DisposeAsync();
        }
    }

    private AutomationTaskService Service() =>
        new(_workers, _fixture.Db.Bus, new AlertNotificationService(_fixture.Db.Time), _fixture.Db.Licenses, _fixture.Heartbeat(), _fixture.Db.Time,
            NullLogger<AutomationTaskService>.Instance);

    private async Task<(Client Client, Site Site, Endpoint Endpoint)> SeedAsync(string prefix, EndpointTier tier = EndpointTier.Managed)
    {
        var client = await _fixture.Db.CreateClientAsync();
        var site = await _fixture.Db.CreateSiteAsync(client.Id, "Tasks " + Guid.NewGuid().ToString("N")[..6]);
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, tier, prefix + "-" + Guid.NewGuid().ToString("N")[..6]);
        return (client, site, endpoint);
    }

    /// <summary>A task that runs every 15 minutes all day, from yesterday.</summary>
    private static Action<AutomationTask> EveryQuarter(Action<AutomationTask>? more = null) => t =>
    {
        t.ScheduleKind = TaskScheduleKind.Daily;
        t.StartDate = t.StartDate.AddDays(-1);
        t.StartMinute = 0;
        t.RepeatMinutes = 15;
        more?.Invoke(t);
    };

    private async Task<List<Job>> JobsAsync(Guid endpointId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Jobs.AsNoTracking().Where(j => j.EndpointId == endpointId).OrderBy(j => j.CreatedAt).ToListAsync();
    }

    private async Task<List<AutomationTaskRunTarget>> TargetsAsync(Guid taskId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.AutomationTaskRunTargets.AsNoTracking().Where(t => t.AutomationTaskId == taskId).OrderBy(t => t.DueAt).ToListAsync();
    }

    private async Task PassAsync(AutomationTaskService service)
    {
        await service.StartRunsAsync(CancellationToken.None);
        await service.FollowOutcomesAsync(CancellationToken.None);
        await service.StartJobsAsync(CancellationToken.None);
    }

    private async Task EndJobAsync(Guid jobId, JobState state, int? exitCode)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        job.Signature = new byte[64];
        job.State = state;
        job.ExitCode = exitCode;
        job.CompletedAt = Now;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_task_whose_schedule_cannot_be_read_never_holds_back_the_tasks_of_the_others()
    {
        var (_, site, _) = await SeedAsync("BROKEN");
        await _fixture.Db.CreateTaskAsync(site, EveryQuarter(t => t.StartDate = DateOnly.MinValue));
        await _fixture.Db.CreateTaskAsync(site, EveryQuarter(t => (t.StartDate, t.EndDate) = (DateOnly.MinValue, DateOnly.MaxValue)));
        var (_, otherSite, endpoint) = await SeedAsync("FINE");
        await _fixture.Db.CreateTaskAsync(otherSite, EveryQuarter());
        var service = Service();
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
        Assert.Single(await JobsAsync(endpoint.Id));
    }

    [Fact]
    public async Task Targets_that_wait_for_the_previous_run_never_take_the_places_of_the_others()
    {
        var (client, site, endpoint) = await SeedAsync("WAITING");
        var (waiting, _, _) = await _fixture.Db.CreateTaskAsync(site, EveryQuarter(t => t.Overlap = TaskOverlap.Wait));
        var service = Service();
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
        var running = Assert.Single(await JobsAsync(endpoint.Id));

        // More runs of the same task than a pass reads, all waiting for that job, and one of another task that came later.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var run = await db.AutomationTaskRuns.AsNoTracking().FirstAsync(r => r.AutomationTaskId == waiting.Id);
            for (var i = 0; i < AutomationTaskService.BatchSize + 5; i++)
            {
                var copy = await db.AutomationTaskRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
                copy.Id = Guid.NewGuid();
                copy.OccurrenceAt = run.OccurrenceAt.AddMinutes(-1 - i);
                db.AutomationTaskRuns.Add(copy);
                db.AutomationTaskRunTargets.Add(new AutomationTaskRunTarget
                {
                    RunId = copy.Id, EndpointId = endpoint.Id, ClientId = client.Id, AutomationTaskId = waiting.Id, DueAt = Now.AddMinutes(-60), ValidUntil = Now.AddDays(1)
                });
            }

            await db.SaveChangesAsync();
        }

        var (_, otherSite, other) = await SeedAsync("PASSED-BY");
        await _fixture.Db.CreateTaskAsync(otherSite, EveryQuarter());
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await service.StartRunsAsync(CancellationToken.None);
        await service.StartJobsAsync(CancellationToken.None);

        Assert.Single(await JobsAsync(other.Id));
        Assert.Equal(running.Id, Assert.Single(await JobsAsync(endpoint.Id)).Id);
        Assert.Equal(0, await service.StartJobsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_schedule_starts_a_job_without_a_user_for_every_endpoint_from_the_moment_the_task_exists()
    {
        var (_, site, endpoint) = await SeedAsync("SCHED");
        var (task, script, version) = await _fixture.Db.CreateTaskAsync(site, EveryQuarter());
        var service = Service();

        // The first pass only starts counting: yesterday's occurrences do not run.
        await PassAsync(service);
        Assert.Empty(await JobsAsync(endpoint.Id));

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);

        var job = Assert.Single(await JobsAsync(endpoint.Id));
        Assert.Equal((task.Id, script.Id, version.Id, AutomationTasks.AutomaticInitiator), (job.TaskId!.Value, job.ScriptId!.Value, job.ScriptVersionId!.Value, job.InitiatedByUserId));
        Assert.Equal(JobState.PendingSignature, job.State);
        Assert.StartsWith("Fleeto (task ", job.InitiatedByName);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == job.Id && r.Kind == SigningRequestKind.Job));
        var run = await db.AutomationTaskRuns.SingleAsync(r => r.Id == job.TaskRunId);
        Assert.Equal(TaskTrigger.Schedule, run.Trigger);
        Assert.True(AutomationTasks.IsOccurrence(task, run.OccurrenceAt));
    }

    private async Task<AutomationTaskState> StateAsync(Guid taskId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.AutomationTaskStates.AsNoTracking().SingleAsync(s => s.AutomationTaskId == taskId);
    }

    [Fact]
    public async Task A_pass_without_news_leaves_the_state_alone_so_its_notification_cannot_wake_the_loop_again()
    {
        // Found in 0.8.0-alpha.12: an ended schedule and an alert still inside the lookback touched the state every pass, and
        // the notification of that change woke the loop at once, about 45 passes a second.
        var (client, site, endpoint) = await SeedAsync("QUIET");
        var checkId = Guid.NewGuid();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var template = new MonitoringTemplate { Id = Guid.NewGuid(), Name = "Quiet " + checkId, CreatedAt = Now, UpdatedAt = Now };
            db.MonitoringTemplates.Add(template);
            db.CheckDefinitions.Add(new CheckDefinition
            {
                Id = checkId, MonitoringTemplateId = template.Id, Name = "Print spooler", Type = CheckType.ServiceRunning,
                ParametersJson = """{"service":"Spooler"}""", CreatedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var (ended, _, _) = await _fixture.Db.CreateTaskAsync(site, EveryQuarter(t => t.EndDate = t.StartDate));
        var (onAlert, _, _) = await _fixture.Db.CreateTaskAsync(site, t => t.TriggerCheckIds = [checkId]);
        var service = Service();
        await PassAsync(service);

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, Kind = AlertKind.Check, CheckDefinitionId = checkId,
                Target = Guid.NewGuid().ToString(), Severity = AlertSeverity.Critical, Title = "Print spooler is stopped", OpenedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        await PassAsync(service);
        var (endedBefore, alertBefore) = (await StateAsync(ended.Id), await StateAsync(onAlert.Id));

        // The clock of the test database starts at the real time, so the minute below can pass a quarter hour of a schedule an earlier
        // test left behind; only the two tasks of this test may count.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.AutomationTasks.Where(t => t.Id != ended.Id && t.Id != onAlert.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, false));
        }
        Assert.Null(endedBefore.NextOccurrenceAt);

        // Within the lookback of the alert: the next passes find nothing new and write nothing.
        _fixture.Db.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await service.StartRunsAsync(CancellationToken.None));
        _fixture.Db.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await service.StartRunsAsync(CancellationToken.None));

        Assert.Equal(endedBefore.UpdatedAt, (await StateAsync(ended.Id)).UpdatedAt);
        Assert.Equal(alertBefore.UpdatedAt, (await StateAsync(onAlert.Id)).UpdatedAt);
        Assert.Single(await JobsAsync(endpoint.Id));
    }

    [Fact]
    public async Task An_endpoint_where_the_previous_run_still_runs_is_skipped_or_waits_as_the_task_says()
    {
        var (_, site, endpoint) = await SeedAsync("OVERLAP");
        var (skipTask, _, _) = await _fixture.Db.CreateTaskAsync(site, EveryQuarter());
        var (waitTask, _, _) = await _fixture.Db.CreateTaskAsync(site, EveryQuarter(t => t.Overlap = TaskOverlap.Wait));
        var service = Service();
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
        Assert.Equal(2, (await JobsAsync(endpoint.Id)).Count);

        // The jobs are still queued when the next occurrence passes.
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);

        var skipped = (await TargetsAsync(skipTask.Id))[^1];
        Assert.Equal((TaskTargetState.Skipped, AutomationTaskService.PreviousRunningReason), (skipped.State, skipped.Reason));
        var waiting = (await TargetsAsync(waitTask.Id))[^1];
        Assert.Equal(TaskTargetState.Pending, waiting.State);

        // Once the previous job ended, the waiting endpoint starts.
        var first = (await JobsAsync(endpoint.Id)).Single(j => j.TaskId == waitTask.Id);
        await EndJobAsync(first.Id, JobState.Succeeded, 0);
        await PassAsync(service);
        Assert.Equal(TaskTargetState.Started, (await TargetsAsync(waitTask.Id))[^1].State);
    }

    [Fact]
    public async Task An_endpoint_that_cannot_run_the_script_is_listed_as_skipped_and_an_agent_only_one_is_left_out()
    {
        var (client, site, windows) = await SeedAsync("PLAT");
        var linux = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "LNX-" + Guid.NewGuid().ToString("N")[..6]);
        var agentOnly = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.AgentOnly, "FREE-" + Guid.NewGuid().ToString("N")[..6]);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == linux.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "linux"));
        }

        var (task, _, _) = await _fixture.Db.CreateTaskAsync(site, EveryQuarter());
        var service = Service();
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);

        var targets = await TargetsAsync(task.Id);
        Assert.Equal(TaskTargetState.Started, targets.Single(t => t.EndpointId == windows.Id).State);
        Assert.Equal(TaskTargetState.Skipped, targets.Single(t => t.EndpointId == linux.Id).State);
        Assert.Contains("does not run on this operating system", targets.Single(t => t.EndpointId == linux.Id).Reason);
        Assert.DoesNotContain(targets, t => t.EndpointId == agentOnly.Id);
        Assert.All(targets, t => Assert.Equal(client.Id, t.ClientId));
    }

    [Fact]
    public async Task An_alert_of_a_chosen_check_starts_the_task_on_its_endpoint_at_most_once_an_hour()
    {
        var (client, site, endpoint) = await SeedAsync("ALERT");
        var checkId = Guid.NewGuid();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var template = new MonitoringTemplate { Id = Guid.NewGuid(), Name = "Spooler " + checkId, CreatedAt = Now, UpdatedAt = Now };
            db.MonitoringTemplates.Add(template);
            db.CheckDefinitions.Add(new CheckDefinition
            {
                Id = checkId, MonitoringTemplateId = template.Id, Name = "Print spooler", Type = CheckType.ServiceRunning,
                ParametersJson = """{"service":"Spooler"}""", CreatedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var (task, _, _) = await _fixture.Db.CreateTaskAsync(site, t => t.TriggerCheckIds = [checkId]);
        var service = Service();
        await PassAsync(service);

        async Task OpenAlertAsync()
        {
            _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, Kind = AlertKind.Check, CheckDefinitionId = checkId,
                Target = Guid.NewGuid().ToString(), Severity = AlertSeverity.Critical, Title = "Print spooler is stopped", OpenedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        await OpenAlertAsync();
        await PassAsync(service);
        var job = Assert.Single(await JobsAsync(endpoint.Id));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var run = await db.AutomationTaskRuns.SingleAsync(r => r.Id == job.TaskRunId);
            Assert.Equal((TaskTrigger.CheckAlert, "Print spooler"), (run.Trigger, run.CheckName));
        }

        await OpenAlertAsync();
        await PassAsync(service);
        Assert.Single(await JobsAsync(endpoint.Id));
        Assert.Single(await TargetsAsync(task.Id));
    }

    [Fact]
    public async Task An_endpoint_switched_to_managed_starts_the_task_once()
    {
        var (_, site, endpoint) = await SeedAsync("MANAGED", EndpointTier.AgentOnly);
        var (task, _, _) = await _fixture.Db.CreateTaskAsync(site, t => t.OnManaged = true);
        var service = Service();
        await PassAsync(service);

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var row = await db.Endpoints.SingleAsync(e => e.Id == endpoint.Id);
            (row.Tier, row.ManagedSince) = (EndpointTier.Managed, Now);
            await db.SaveChangesAsync();
        }

        await PassAsync(service);
        await PassAsync(service);

        var job = Assert.Single(await JobsAsync(endpoint.Id));
        Assert.Equal(task.Id, job.TaskId);
    }

    [Fact]
    public async Task A_failed_run_opens_an_alert_on_the_endpoint_and_the_next_successful_run_resolves_it()
    {
        var (_, site, endpoint) = await SeedAsync("FAIL");
        var (task, _, _) = await _fixture.Db.CreateTaskAsync(site, EveryQuarter(t => t.AlertSeverity = AlertSeverity.Critical));
        var service = Service();
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);

        var first = Assert.Single(await JobsAsync(endpoint.Id));
        await EndJobAsync(first.Id, JobState.Failed, 3);
        await PassAsync(service);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var alert = await db.Alerts.SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.Task);
            Assert.Equal((task.Id.ToString(), AlertSeverity.Critical, AlertState.Open), (alert.Target, alert.Severity, alert.State));
            Assert.Contains("exit code 3", alert.Title);
        }

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
        var second = (await JobsAsync(endpoint.Id)).Single(j => j.Id != first.Id);
        await EndJobAsync(second.Id, JobState.Succeeded, 0);
        await PassAsync(service);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var alert = await db.Alerts.SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.Task);
            Assert.Equal((AlertState.Resolved, AutomationTaskService.ResolvedReason), (alert.State, alert.ResolvedReason));
        }
    }

    [Fact]
    public async Task A_task_that_is_switched_off_starts_nothing()
    {
        var (_, site, endpoint) = await SeedAsync("OFF");
        await _fixture.Db.CreateTaskAsync(site, EveryQuarter(t => t.Enabled = false));
        var service = Service();
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);

        Assert.Empty(await JobsAsync(endpoint.Id));
    }

    [Fact]
    public async Task Many_alerts_or_switches_at_one_moment_start_the_task_on_every_endpoint()
    {
        const int many = AutomationTaskService.EventPageSize + 60;
        var (client, site, last) = await SeedAsync("MANY");
        var checkId = Guid.NewGuid();
        var endpoints = new List<Guid> { last.Id };
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var template = new MonitoringTemplate { Id = Guid.NewGuid(), Name = "Many " + checkId, CreatedAt = Now, UpdatedAt = Now };
            db.MonitoringTemplates.Add(template);
            db.CheckDefinitions.Add(new CheckDefinition
            {
                Id = checkId, MonitoringTemplateId = template.Id, Name = "Print spooler", Type = CheckType.ServiceRunning,
                ParametersJson = """{"service":"Spooler"}""", CreatedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
            // Copies of the seeded endpoint: enough to fill more than a page.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TABLE copy AS SELECT e.* FROM "Endpoints" e, generate_series(1, {0}) WHERE e."Id" = {1};
                UPDATE copy SET "Id" = gen_random_uuid();
                INSERT INTO "Endpoints" SELECT * FROM copy;
                DROP TABLE copy;
                """, many - 1, last.Id);
            endpoints = await db.Endpoints.Where(e => e.SiteId == site.Id).Select(e => e.Id).ToListAsync();
        }

        Assert.Equal(many, endpoints.Count);
        var (onAlert, _, _) = await _fixture.Db.CreateTaskAsync(site, t => t.TriggerCheckIds = [checkId]);
        var (onManaged, _, _) = await _fixture.Db.CreateTaskAsync(site, t => t.OnManaged = true);
        var service = Service();
        await service.StartRunsAsync(CancellationToken.None);

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // First many alerts of one endpoint, then one of every other, all at the same moment or later.
            db.Alerts.AddRange(Enumerable.Range(0, AutomationTaskService.EventPageSize + 5).Select(_ => AlertOf(endpoints[0], Now.AddSeconds(-1)))
                .Concat(endpoints.Select(id => AlertOf(id, Now))));
            await db.SaveChangesAsync();
            await db.Endpoints.Where(e => e.SiteId == site.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.ManagedSince, Now));
        }

        await service.StartRunsAsync(CancellationToken.None);
        Assert.Equal(0, await service.StartRunsAsync(CancellationToken.None));

        foreach (var task in new[] { onAlert, onManaged })
        {
            var started = (await TargetsAsync(task.Id)).Select(t => t.EndpointId).ToList();
            Assert.Equal(many, started.Count);
            Assert.Equal(many, started.Distinct().Count());
        }

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // Nothing left for the other tests, which count the jobs of a pass.
            await db.AutomationTasks.Where(t => t.Id == onAlert.Id || t.Id == onManaged.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, false));
            await db.AutomationTaskRuns.Where(r => r.AutomationTaskId == onAlert.Id || r.AutomationTaskId == onManaged.Id).ExecuteDeleteAsync();
            await db.Endpoints.Where(e => e.SiteId == site.Id).ExecuteDeleteAsync();
        }

        Alert AlertOf(Guid endpointId, DateTime at) => new()
        {
            Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpointId, Kind = AlertKind.Check, CheckDefinitionId = checkId,
            Target = Guid.NewGuid().ToString(), Severity = AlertSeverity.Critical, Title = "Print spooler is stopped", OpenedAt = at, UpdatedAt = at
        };
    }
}
