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
/// The steps of tasks in the workers (0.6.0, decided 2026-10-15), with the production grants and database rules of the workers role:
/// on an endpoint a step starts only when the step before it ended, a restart step becomes a restart job, a failed step stops the
/// run unless its exit code counts as success or it may fail, the run ends with its outcome and an alert that names the step, an
/// endpoint that cannot run every step is skipped before the first, and a run started by hand runs its steps like any other.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class AutomationTaskStepServiceTests : IAsyncLifetime
{
    private readonly WorkersFixture _fixture;
    private NpgsqlDataSource? _workersSource;
    private IFleetoDbContextFactory _workers = null!;

    public AutomationTaskStepServiceTests(WorkersFixture fixture) => _fixture = fixture;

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

    /// <summary>A managed Windows endpoint of this release and a task every 15 minutes on its site with these steps after its own script.</summary>
    private async Task<(Endpoint Endpoint, AutomationTask Task, IReadOnlyList<AutomationTaskStep> Steps)> SeedAsync(string prefix, string agentVersion,
        Action<AutomationTaskStep>? firstStep, params AutomationTaskStep[] more)
    {
        var client = await _fixture.Db.CreateClientAsync();
        var site = await _fixture.Db.CreateSiteAsync(client.Id, "Steps " + Guid.NewGuid().ToString("N")[..6]);
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, prefix + "-" + Guid.NewGuid().ToString("N")[..6]);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.AgentVersion, agentVersion));
        }

        var (task, script, _) = await _fixture.Db.CreateTaskAsync(site, t =>
        {
            t.ScheduleKind = TaskScheduleKind.Daily;
            t.StartDate = t.StartDate.AddDays(-1);
            t.StartMinute = 0;
            t.RepeatMinutes = 15;
        });
        var first = new AutomationTaskStep { Kind = TaskStepKind.Script, ScriptId = script.Id };
        firstStep?.Invoke(first);
        var steps = await _fixture.Db.AddTaskStepsAsync(task, [first, .. more]);
        return (endpoint, task, steps);
    }

    private async Task<List<Job>> JobsAsync(Guid endpointId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Jobs.AsNoTracking().Where(j => j.EndpointId == endpointId).OrderBy(j => j.CreatedAt).ToListAsync();
    }

    /// <summary>The job of a step (the test clock stands still, so jobs cannot be told apart by when they were written).</summary>
    private async Task<Job> JobOfAsync(Guid endpointId, AutomationTaskStep step, Guid? runId = null) =>
        Assert.Single(await JobsAsync(endpointId), j => j.TaskStepId == step.Id && (runId is null || j.TaskRunId == runId));

    private async Task<AutomationTaskRunTarget> TargetAsync(Guid taskId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.AutomationTaskRunTargets.AsNoTracking().Where(t => t.AutomationTaskId == taskId).OrderBy(t => t.DueAt).FirstAsync();
    }

    private static async Task PassAsync(AutomationTaskService service)
    {
        await service.StartRunsAsync(CancellationToken.None);
        await service.FollowOutcomesAsync(CancellationToken.None);
        await service.StartRetriesAsync(CancellationToken.None);
        await service.StartJobsAsync(CancellationToken.None);
    }

    /// <summary>The first pass starts counting; 16 minutes later an occurrence starts the run.</summary>
    private async Task StartRunAsync(AutomationTaskService service)
    {
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
    }

    /// <summary>Ends a job as the gateway would; without <paramref name="exitStatus"/> as a gateway before exit code rules (alpha.23).</summary>
    private async Task EndAsync(Guid jobId, JobState state, int? exitCode = 0, ExitStatus? exitStatus = null)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        job.Signature = new byte[64];
        job.State = state;
        job.Result = JobResult.Exited;
        job.ExitCode = exitCode;
        job.ExitStatus = exitStatus;
        job.CompletedAt = Now;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_steps_run_one_after_the_other_through_a_restart_and_the_run_succeeds_after_the_last()
    {
        var (endpoint, task, steps) = await SeedAsync("STEPS", "0.6.0", null,
            new AutomationTaskStep { Kind = TaskStepKind.Restart, RestartWaitMinutes = 20 }, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);

        var first = Assert.Single(await JobsAsync(endpoint.Id));
        Assert.Equal((steps[0].Id, JobType.Script), (first.TaskStepId, first.Type));
        await PassAsync(service);
        Assert.Single(await JobsAsync(endpoint.Id));

        await EndAsync(first.Id, JobState.Succeeded);
        await PassAsync(service);
        var restart = await JobOfAsync(endpoint.Id, steps[1]);
        Assert.Equal((steps[1].Id, JobType.Restart, (Guid?)null, 20 * 60), (restart.TaskStepId, restart.Type, restart.ScriptId, restart.TimeoutSeconds));
        Assert.Equal((first.TaskRunId, AutomationTasks.AutomaticInitiator), (restart.TaskRunId, restart.InitiatedByUserId));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == restart.Id));
        }

        await EndAsync(restart.Id, JobState.Succeeded);
        await PassAsync(service);
        var last = await JobOfAsync(endpoint.Id, steps[2]);
        Assert.Null((await TargetAsync(task.Id)).FinishedAt);

        await EndAsync(last.Id, JobState.Succeeded);
        await PassAsync(service);
        var target = await TargetAsync(task.Id);
        Assert.Equal((TaskTargetOutcome.Succeeded, last.Id), (target.Outcome, target.JobId));
        Assert.NotNull(target.FinishedAt);
        Assert.Equal(3, (await JobsAsync(endpoint.Id)).Count);
    }

    [Fact]
    public async Task Steps_that_change_place_during_a_run_never_run_one_twice_and_hold_nothing_back()
    {
        var (endpoint, task, steps) = await SeedAsync("SWAP", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var (other, otherTask, otherSteps) = await SeedAsync("BESIDE", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[0])).Id, JobState.Succeeded);
        await PassAsync(service);
        // The first step now comes after the second, which is running.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var (id, position) in new[] { (steps[0].Id, 90), (steps[1].Id, 1), (steps[0].Id, 2) })
            {
                await db.AutomationTaskSteps.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Position, position));
            }
        }

        await EndAsync((await JobOfAsync(endpoint.Id, steps[1])).Id, JobState.Succeeded);
        await EndAsync((await JobOfAsync(other.Id, otherSteps[0])).Id, JobState.Succeeded);
        await PassAsync(service);

        var target = await TargetAsync(task.Id);
        Assert.Equal((TaskTargetOutcome.Failed, AutomationTaskService.StepsChangedReason), (target.Outcome, target.Reason));
        Assert.Equal(2, (await JobsAsync(endpoint.Id)).Count);
        await JobOfAsync(other.Id, otherSteps[1]);
        Assert.Null((await TargetAsync(otherTask.Id)).FinishedAt);
    }

    [Fact]
    public async Task A_task_forgets_what_it_missed_while_it_was_off_and_a_time_in_the_future()
    {
        var (endpoint, task, _) = await SeedAsync("OFF", "0.6.0", null);
        var service = Service();
        await PassAsync(service);
        async Task ChangeAsync(Func<FleetoDbContext, Task> change)
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await change(db);
        }

        await ChangeAsync(db => db.AutomationTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, false).SetProperty(t => t.CatchUp, true)));
        await PassAsync(service);
        _fixture.Db.Time.Advance(TimeSpan.FromHours(3));
        await PassAsync(service);
        await ChangeAsync(db => db.AutomationTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, true)));
        await PassAsync(service);
        await PassAsync(service);
        Assert.Empty(await JobsAsync(endpoint.Id));

        var future = Now.AddDays(40);
        await ChangeAsync(db => db.AutomationTaskStates.Where(s => s.AutomationTaskId == task.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.LastOccurrenceAt, future).SetProperty(x => x.AlertsSeenUntil, future).SetProperty(x => x.ManagedSeenUntil, future)));
        await PassAsync(service);
        Assert.Empty(await JobsAsync(endpoint.Id));
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
        Assert.Single(await JobsAsync(endpoint.Id));
    }

    [Fact]
    public async Task After_a_restore_nothing_the_backup_still_had_open_starts()
    {
        var (endpoint, task, _) = await SeedAsync("RESTORE", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        var open = Assert.Single(await JobsAsync(endpoint.Id));
        var restartId = Guid.NewGuid();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.EndpointRestarts.Add(new EndpointRestart
            {
                Id = restartId, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, DueAt = Now.AddHours(1), RequestedByUserId = Guid.NewGuid(),
                RequestedByName = "Admin", RequestedAt = Now
            });
            await db.SaveChangesAsync();
        }

        // The database comes back a day later.
        _fixture.Db.Time.Advance(TimeSpan.FromDays(1));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.True((await Infrastructure.Services.RestoreSettlement.RunAsync(db, Now)).Jobs >= 1);
        }

        await PassAsync(service);
        await PassAsync(service);
        var job = Assert.Single(await JobsAsync(endpoint.Id));
        Assert.Equal((open.Id, JobState.Cancelled, Infrastructure.Services.RestoreSettlement.Reason), (job.Id, job.State, job.Error));
        Assert.Equal(TaskTargetOutcome.Cancelled, (await TargetAsync(task.Id)).Outcome);
        await using var check = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(EndpointRestartState.Failed, (await check.EndpointRestarts.AsNoTracking().SingleAsync(r => r.Id == restartId)).State);
        Assert.True(await check.AuditEntries.AnyAsync(a => a.Action == Core.Interfaces.AuditActions.InstanceRestored));
    }

    [Fact]
    public async Task After_a_restore_a_run_under_way_starts_no_later_step_and_nothing_changes_in_Action1()
    {
        var (endpoint, task, steps) = await SeedAsync("RESTORE2", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        var first = Assert.Single(await JobsAsync(endpoint.Id));
        var (operation, create, request) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var integration = await db.Integrations.SingleOrDefaultAsync(i => i.Type == IntegrationType.Action1);
            if (integration is null)
            {
                db.Integrations.Add(integration = new Integration { Id = Guid.NewGuid(), Type = IntegrationType.Action1, Region = Action1Region.Europe, CredentialName = "restore", EncryptedCredentials = "sealed", CreatedAt = Now, UpdatedAt = Now });
            }

            (integration.Enabled, integration.RemovalRequestedAt, integration.RemovalRequestedByName) = (true, Now, "admin");
            db.IntegrationOperations.AddRange(
                new IntegrationOperation { Id = operation, IntegrationId = integration.Id, Kind = IntegrationOperationKind.DeleteTenant, ExternalTenantId = "org", Name = "Gone", CreatedAt = Now, NextAttemptAt = Now },
                new IntegrationOperation { Id = create, IntegrationId = integration.Id, Kind = IntegrationOperationKind.CreateTenant, Name = "New", CreatedAt = Now, NextAttemptAt = Now });
            db.PatchRequests.Add(new PatchRequest { Id = request, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, RequestedByUserId = Guid.NewGuid(), RequestedByName = "Admin", RequestedAt = Now });
            db.IntegrationAutomations.Add(new IntegrationAutomation
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = Guid.NewGuid(), PatchPolicyId = Guid.NewGuid(), ExternalTenantId = "org",
                ExternalAutomationId = "restore", SyncedHash = "old", CreatedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        // The first step ended just before the backup was made.
        await EndAsync(first.Id, JobState.Succeeded, 0, ExitStatus.Success);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await Infrastructure.Services.RestoreSettlement.RunAsync(db, Now);
        }

        await PassAsync(service);
        await PassAsync(service);
        Assert.Single(await JobsAsync(endpoint.Id));

        await using var check = _fixture.Db.DbFactory.CreateSystem();
        Assert.True((await check.IntegrationOperations.AsNoTracking().SingleAsync(o => o.Id == operation)).IsStopped);
        Assert.False((await check.IntegrationOperations.AsNoTracking().SingleAsync(o => o.Id == create)).IsStopped);
        Assert.NotNull((await check.PatchRequests.AsNoTracking().SingleAsync(r => r.Id == request)).Failure);
        Assert.Equal((false, (DateTime?)null), await check.Integrations.Where(i => i.Type == IntegrationType.Action1)
            .Select(i => new ValueTuple<bool, DateTime?>(i.Enabled, i.RemovalRequestedAt)).SingleAsync());
        Assert.Equal(string.Empty, (await check.IntegrationAutomations.AsNoTracking().SingleAsync(a => a.ExternalAutomationId == "restore")).SyncedHash);
        await check.Integrations.ExecuteDeleteAsync();
    }

    [Fact]
    public async Task A_failed_step_stops_the_run_and_its_alert_names_the_step()
    {
        var (endpoint, task, _) = await SeedAsync("STOP", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);

        await EndAsync(Assert.Single(await JobsAsync(endpoint.Id)).Id, JobState.Failed, 2);
        await PassAsync(service);

        Assert.Single(await JobsAsync(endpoint.Id));
        Assert.Equal(TaskTargetOutcome.Failed, (await TargetAsync(task.Id)).Outcome);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var alert = await db.Alerts.SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.Task);
        Assert.Contains("exit code 2 at step 1", alert.Title);
    }

    [Fact]
    public async Task A_warning_lets_the_run_go_on_opens_a_warning_a_later_failure_raises_it_and_a_clean_run_resolves_it()
    {
        var (endpoint, task, steps) = await SeedAsync("WARN", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.AutomationTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.AlertSeverity, AlertSeverity.Critical));
        }

        var service = Service();
        await StartRunAsync(service);

        // Exit code 1 that the script lists as a warning: the gateway ended the job as succeeded, so the next step starts.
        await EndAsync((await JobOfAsync(endpoint.Id, steps[0])).Id, JobState.Succeeded, 1, ExitStatus.Warning);
        await PassAsync(service);
        var firstRun = (await JobOfAsync(endpoint.Id, steps[0])).TaskRunId;
        await EndAsync((await JobOfAsync(endpoint.Id, steps[1], firstRun)).Id, JobState.Succeeded, 0, ExitStatus.Success);
        await PassAsync(service);

        var target = await TargetAsync(task.Id);
        Assert.Equal((TaskTargetOutcome.Succeeded, true), (target.Outcome, target.HasWarning));
        Alert alert;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.Task && a.State != AlertState.Resolved);
        }

        Assert.Equal(AlertSeverity.Warning, alert.Severity);
        Assert.Contains("ended with a warning (exit code 1) at step 1", alert.Title);

        // The next run fails: the same alert goes up to the severity of the task.
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
        var secondFirst = Assert.Single(await JobsAsync(endpoint.Id), j => j.TaskStepId == steps[0].Id && j.TaskRunId != firstRun);
        await EndAsync(secondFirst.Id, JobState.Failed, 3, ExitStatus.Error);
        await PassAsync(service);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var raised = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.Task && a.State != AlertState.Resolved);
            Assert.Equal((alert.Id, AlertSeverity.Critical), (raised.Id, raised.Severity));
            Assert.Contains("exit code 3 at step 1", raised.Title);
        }

        // A run without a warning resolves it.
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);
        var runs = (await JobsAsync(endpoint.Id)).Select(j => j.TaskRunId).Distinct().ToList();
        var third = runs.Last();
        await EndAsync((await JobOfAsync(endpoint.Id, steps[0], third)).Id, JobState.Succeeded, 4, ExitStatus.Info);
        await PassAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[1], third)).Id, JobState.Succeeded, 0, ExitStatus.Success);
        await PassAsync(service);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.False(await db.Alerts.AnyAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.Task && a.State != AlertState.Resolved));
        }
    }

    [Fact]
    public async Task A_job_that_ended_before_exit_code_rules_still_passes_with_a_code_its_step_counted_and_a_step_that_may_fail_lets_the_run_go_on()
    {
        var (endpoint, task, steps) = await SeedAsync("GOON", "0.6.0", s => s.SuccessExitCodes = [3],
            new AutomationTaskStep { Kind = TaskStepKind.Script, ContinueOnFailure = true }, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);

        await EndAsync((await JobOfAsync(endpoint.Id, steps[0])).Id, JobState.Failed, 3);
        await PassAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[1])).Id, JobState.Failed, 1);
        await PassAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[2])).Id, JobState.Succeeded);
        await PassAsync(service);

        Assert.Equal(TaskTargetOutcome.Failed, (await TargetAsync(task.Id)).Outcome);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Contains("at step 2", (await db.Alerts.SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.Task)).Title);
    }

    [Fact]
    public async Task An_endpoint_that_cannot_restart_is_skipped_before_the_first_step()
    {
        var (endpoint, task, _) = await SeedAsync("OLDAGENT", "0.5.0", null, new AutomationTaskStep { Kind = TaskStepKind.Restart, RestartWaitMinutes = 30 });
        var service = Service();
        await StartRunAsync(service);

        Assert.Empty(await JobsAsync(endpoint.Id));
        var target = await TargetAsync(task.Id);
        Assert.Equal(TaskTargetState.Skipped, target.State);
        Assert.Contains("cannot restart it yet", target.Reason);
    }

    [Fact]
    public async Task A_run_that_is_still_between_two_steps_keeps_the_next_run_off_the_endpoint()
    {
        var (endpoint, task, _) = await SeedAsync("BETWEEN", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        await EndAsync(Assert.Single(await JobsAsync(endpoint.Id)).Id, JobState.Succeeded);
        await PassAsync(service);
        Assert.Equal(2, (await JobsAsync(endpoint.Id)).Count);

        // The next occurrence comes while step 2 still waits for its signature.
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await PassAsync(service);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var targets = await db.AutomationTaskRunTargets.AsNoTracking().Where(t => t.AutomationTaskId == task.Id).OrderBy(t => t.DueAt).ToListAsync();
        Assert.Equal(2, targets.Count);
        Assert.Equal((TaskTargetState.Skipped, AutomationTaskService.PreviousRunningReason), (targets[1].State, targets[1].Reason));
    }

    [Fact]
    public async Task A_run_started_by_hand_runs_its_steps_without_a_user_on_the_job_and_without_waiting_15_minutes()
    {
        var (endpoint, task, steps) = await SeedAsync("MANUAL", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        var scheduled = Assert.Single(await JobsAsync(endpoint.Id));
        await EndAsync(scheduled.Id, JobState.Failed, 1);
        await PassAsync(service);

        // A user presses Run now a minute after the scheduled run: web writes the run with the user and a waiting endpoint.
        var userId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var run = new AutomationTaskRun
            {
                Id = runId, AutomationTaskId = task.Id, ClientId = endpoint.ClientId, Trigger = TaskTrigger.Manual, OccurrenceAt = Now,
                InitiatedByName = "Tess", InitiatedByUserId = userId, CreatedAt = Now
            };
            db.AutomationTaskRuns.Add(run);
            db.AutomationTaskRunTargets.Add(new AutomationTaskRunTarget
            {
                RunId = run.Id, EndpointId = endpoint.Id, ClientId = endpoint.ClientId, AutomationTaskId = task.Id, DueAt = Now,
                ValidUntil = Now.AddHours(24), UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        await PassAsync(service);

        var job = await JobOfAsync(endpoint.Id, steps[0], runId);
        Assert.Equal((AutomationTasks.AutomaticInitiator, "Tess"), (job.InitiatedByUserId, job.InitiatedByName));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // A step run again (0.9.0)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>A user asks to run a step again, as web writes it. The clock stands still, so a scheduled run cannot come in between.</summary>
    private async Task<Guid> RetryAsync(Guid taskId, Guid endpointId, AutomationTaskStep step)
    {
        var target = await TargetAsync(taskId);
        var retry = new AutomationTaskStepRetry
        {
            Id = Guid.NewGuid(), RunId = target.RunId, EndpointId = endpointId, ClientId = target.ClientId, AutomationTaskId = taskId, TaskStepId = step.Id,
            RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tess", RequestedAt = Now
        };
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.AutomationTaskStepRetries.Add(retry);
        await db.SaveChangesAsync();
        return retry.Id;
    }

    private async Task<Job> RetryJobAsync(Guid retryId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.TaskRetryId == retryId);
    }

    private async Task<Alert?> OpenAlertAsync(Guid endpointId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Alerts.AsNoTracking().SingleOrDefaultAsync(a => a.EndpointId == endpointId && a.Kind == AlertKind.Task && a.State != AlertState.Resolved);
    }

    /// <summary>The job a run wrote by itself for a step (not one run again).</summary>
    private async Task<Job> FirstJobOfAsync(Guid endpointId, AutomationTaskStep step) =>
        Assert.Single(await JobsAsync(endpointId), j => j.TaskStepId == step.Id && j.TaskRetryId == null);

    [Fact]
    public async Task A_failed_step_that_passes_when_run_again_turns_the_run_into_a_success_and_resolves_its_alert_without_running_the_next_step()
    {
        // Step 2 may fail, so step 3 ran: only step 2 is wrong.
        var (endpoint, task, steps) = await SeedAsync("RETRY", "0.6.0", null,
            new AutomationTaskStep { Kind = TaskStepKind.Script, ContinueOnFailure = true }, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[0])).Id, JobState.Succeeded);
        await PassAsync(service);
        var failed = await JobOfAsync(endpoint.Id, steps[1]);
        await EndAsync(failed.Id, JobState.Failed, 1, ExitStatus.Error);
        await PassAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[2])).Id, JobState.Succeeded);
        await PassAsync(service);
        Assert.Equal(TaskTargetOutcome.Failed, (await TargetAsync(task.Id)).Outcome);
        Assert.NotNull(await OpenAlertAsync(endpoint.Id));

        var retryId = await RetryAsync(task.Id, endpoint.Id, steps[1]);
        await PassAsync(service);
        var again = await RetryJobAsync(retryId);
        Assert.Equal((steps[1].Id, failed.TaskRunId, AutomationTasks.AutomaticInitiator, "Tess"),
            (again.TaskStepId, again.TaskRunId, again.InitiatedByUserId, again.InitiatedByName));
        var busy = await TargetAsync(task.Id);
        Assert.Equal((again.Id, (DateTime?)null, (TaskTargetOutcome?)null), (busy.JobId, busy.FinishedAt, busy.Outcome));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == again.Id));
        }

        await EndAsync(again.Id, JobState.Succeeded);
        await PassAsync(service);

        var target = await TargetAsync(task.Id);
        Assert.Equal((TaskTargetOutcome.Succeeded, (string?)null), (target.Outcome, target.Reason));
        Assert.Null(await OpenAlertAsync(endpoint.Id));
        Assert.Equal(4, (await JobsAsync(endpoint.Id)).Count);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.NotNull((await db.AutomationTaskStepRetries.AsNoTracking().SingleAsync(r => r.Id == retryId)).FinishedAt);
        }
    }

    [Fact]
    public async Task A_run_that_stopped_succeeds_once_the_failed_step_and_the_steps_after_it_ran_again_one_by_one()
    {
        var (endpoint, task, steps) = await SeedAsync("RESUME", "0.6.0", null,
            new AutomationTaskStep { Kind = TaskStepKind.Script }, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[0])).Id, JobState.Succeeded);
        await PassAsync(service);
        await EndAsync((await JobOfAsync(endpoint.Id, steps[1])).Id, JobState.Failed, 2, ExitStatus.Error);
        await PassAsync(service);
        Assert.Equal(2, (await JobsAsync(endpoint.Id)).Count);
        var alert = await OpenAlertAsync(endpoint.Id);
        Assert.NotNull(alert);

        // Step 2 passes now, step 3 never ran: the run is not finished yet, and the alert stays.
        var second = await RetryAsync(task.Id, endpoint.Id, steps[1]);
        await PassAsync(service);
        await EndAsync((await RetryJobAsync(second)).Id, JobState.Succeeded);
        await PassAsync(service);
        var target = await TargetAsync(task.Id);
        Assert.Equal(TaskTargetOutcome.Failed, target.Outcome);
        Assert.Equal(AutomationTaskService.NotRunReason([3]), target.Reason);
        Assert.Equal(alert!.Id, (await OpenAlertAsync(endpoint.Id))?.Id);
        Assert.DoesNotContain(await JobsAsync(endpoint.Id), j => j.TaskStepId == steps[2].Id);

        var third = await RetryAsync(task.Id, endpoint.Id, steps[2]);
        await PassAsync(service);
        await EndAsync((await RetryJobAsync(third)).Id, JobState.Succeeded);
        await PassAsync(service);
        Assert.Equal(TaskTargetOutcome.Succeeded, (await TargetAsync(task.Id)).Outcome);
        Assert.Null(await OpenAlertAsync(endpoint.Id));
    }

    [Fact]
    public async Task A_step_that_fails_again_keeps_the_run_failed_and_its_alert_open()
    {
        var (endpoint, task, steps) = await SeedAsync("AGAIN", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);
        await EndAsync((await FirstJobOfAsync(endpoint.Id, steps[0])).Id, JobState.Failed, 5, ExitStatus.Error);
        await PassAsync(service);
        var alert = await OpenAlertAsync(endpoint.Id);

        var retryId = await RetryAsync(task.Id, endpoint.Id, steps[0]);
        await PassAsync(service);
        await EndAsync((await RetryJobAsync(retryId)).Id, JobState.Failed, 6, ExitStatus.Error);
        await PassAsync(service);

        Assert.Equal(TaskTargetOutcome.Failed, (await TargetAsync(task.Id)).Outcome);
        Assert.Equal(alert!.Id, (await OpenAlertAsync(endpoint.Id))?.Id);
        Assert.DoesNotContain(await JobsAsync(endpoint.Id), j => j.TaskStepId == steps[1].Id);
    }

    [Fact]
    public async Task A_step_is_not_run_again_while_the_run_is_busy_or_once_the_task_is_switched_off()
    {
        var (endpoint, task, steps) = await SeedAsync("BUSYRETRY", "0.6.0", null, new AutomationTaskStep { Kind = TaskStepKind.Script });
        var service = Service();
        await StartRunAsync(service);

        // Step 1 still runs.
        var busy = await RetryAsync(task.Id, endpoint.Id, steps[0]);
        await PassAsync(service);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var retry = await db.AutomationTaskStepRetries.AsNoTracking().SingleAsync(r => r.Id == busy);
            Assert.Equal((AutomationTaskService.RetryBusyReason, (Guid?)null), (retry.Reason, retry.JobId));
            Assert.NotNull(retry.FinishedAt);
        }

        await EndAsync((await FirstJobOfAsync(endpoint.Id, steps[0])).Id, JobState.Failed, 1, ExitStatus.Error);
        await PassAsync(service);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.AutomationTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, false));
        }

        var off = await RetryAsync(task.Id, endpoint.Id, steps[0]);
        await PassAsync(service);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(AutomationTaskService.RetryTaskOffReason, (await db.AutomationTaskStepRetries.AsNoTracking().SingleAsync(r => r.Id == off)).Reason);
            Assert.False(await db.Jobs.AnyAsync(j => j.TaskRetryId != null && j.EndpointId == endpoint.Id));
        }
    }
}
