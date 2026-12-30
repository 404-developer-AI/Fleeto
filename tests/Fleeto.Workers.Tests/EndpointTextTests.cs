using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Endpoints;
using Fleeto.Workers.Integrations;
using Fleeto.Workers.Jobs;
using Fleeto.Workers.VulnerabilityReporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Text of an endpoint never stops a loop that serves every client: a NUL character is left out, a cut never halves a character, and
/// a row the database refuses for one endpoint does not hold back the others that are saved with it.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class EndpointTextTests : IAsyncLifetime
{
    private const string Emoji = "\U0001F600";
    private readonly WorkersFixture _fixture;
    private readonly List<Guid> _clients = [];
    private readonly List<string> _refusals = [];

    public EndpointTextTests(WorkersFixture fixture) => _fixture = fixture;

    private DateTime Now => _fixture.Now;

    public async Task InitializeAsync() => await _fixture.Db.LoadTestLicenseAsync(100_000);

    /// <summary>What these tests leave behind could stop the loops of the other tests, so it goes.</summary>
    public async Task DisposeAsync()
    {
        foreach (var table in _refusals)
        {
            await SqlAsync($"""DROP TRIGGER IF EXISTS test_refuse ON "{table}" """);
        }

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.NotificationChannels.Where(c => c.Name.StartsWith("Text ")).ExecuteDeleteAsync();
        await db.Endpoints.Where(e => _clients.Contains(e.ClientId)).ExecuteDeleteAsync();
    }

    private async Task SqlAsync(string sql)
    {
        await using var command = _fixture.Db.DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The database refuses rows of this endpoint (or other id) in the table, as it refuses a value it cannot hold.</summary>
    private async Task RefuseAsync(string table, string column, Guid id)
    {
        _refusals.Add(table);
        await SqlAsync($"""
            CREATE OR REPLACE FUNCTION test_refuse() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF to_jsonb(NEW)->>TG_ARGV[0] = TG_ARGV[1] THEN RAISE EXCEPTION 'refused by the test' USING ERRCODE = '22021'; END IF;
              RETURN NEW;
            END $$;
            CREATE TRIGGER test_refuse BEFORE INSERT OR UPDATE ON "{table}" FOR EACH ROW EXECUTE FUNCTION test_refuse('{column}', '{id}');
            """);
    }

    private async Task<(Site Site, Endpoint Endpoint)> EndpointAsync(string hostname, EndpointTier tier = EndpointTier.Managed)
    {
        var (client, site) = await _fixture.CreateClientAndSiteAsync();
        _clients.Add(client.Id);
        return (site, await _fixture.Db.CreateEndpointAsync(site, tier, hostname, EndpointClass.Server));
    }

    // ----- Installations by Fleeto -----

    private async Task<Guid> DeploymentAsync(string stdout, Site? at = null)
    {
        var endpoint = at is null ? (await EndpointAsync("SRV-DEPLOY")).Endpoint : await _fixture.Db.CreateEndpointAsync(at, EndpointTier.Managed, "SRV-DEPLOY-2", EndpointClass.Server);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var deployment = new PatchDeployment
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, BatchId = Guid.NewGuid(), Engine = PatchEngine.Fleeto, Scope = PatchDeploymentScope.AllMissing,
            State = PatchDeploymentState.Running, RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tech", RequestedAt = Now
        };
        var target = new PatchDeploymentTarget
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Hostname = endpoint.Hostname, UpdatedAt = Now, JobId = Guid.NewGuid()
        };
        deployment.Targets.Add(target);
        db.PatchDeployments.Add(deployment);
        await db.SaveChangesAsync();
        db.Jobs.Add(new Job
        {
            Id = target.JobId.Value, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = deployment.BatchId, Type = JobType.PatchInstall,
            ScriptName = PatchRules.InstallJobName, CreatedAt = Now, ValidUntil = Now.AddHours(1), InitiatedByUserId = deployment.RequestedByUserId,
            InitiatedByName = "Tech", PatchDeploymentId = deployment.Id, PatchDeploymentTargetId = target.Id, State = JobState.Succeeded,
            Signature = new byte[64], Result = JobResult.Exited, ExitCode = 0, CompletedAt = Now, OutputState = JobOutputState.Complete
        });
        await db.SaveChangesAsync();
        db.JobOutputChunks.Add(new JobOutputChunk
        {
            JobId = target.JobId.Value, ClientId = endpoint.ClientId, Stream = JobStream.Stdout, Sequence = 0, Data = Encoding.UTF8.GetBytes(stdout), ReceivedAt = Now
        });
        await db.SaveChangesAsync();
        return target.Id;
    }

    private async Task<(PatchDeploymentTarget Target, List<PatchDeploymentStep> Steps, PatchDeploymentState State)> TargetAsync(Guid id)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var target = await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == id);
        return (target, await db.PatchDeploymentSteps.AsNoTracking().Where(s => s.TargetId == id).ToListAsync(),
            (await db.PatchDeployments.AsNoTracking().SingleAsync(d => d.Targets.Any(t => t.Id == id))).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_output_of_one_installation_does_not_stop_the_deployments_of_the_others(bool nul)
    {
        var title = nul ? "Update\0 one" : new string('a', 299) + Emoji + "b";
        var first = await DeploymentAsync($"fleeto-patch: installed kb:1 {title}\n");
        var other = await DeploymentAsync("fleeto-patch: installed kb:2 Update two\n");

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);

        var (_, steps, state) = await TargetAsync(first);
        Assert.Equal((nul ? "Update one" : new string('a', 299), PatchDeploymentState.Completed), (Assert.Single(steps).Details, state));
        Assert.Equal("Update two", Assert.Single((await TargetAsync(other)).Steps).Details);
    }

    [Fact]
    public async Task An_installation_that_cannot_be_stored_ends_as_unknown_and_the_others_are_followed()
    {
        var first = await DeploymentAsync("fleeto-patch: installed kb:1 Update one\n");
        var other = await DeploymentAsync("fleeto-patch: installed kb:2 Update two\n");
        await RefuseAsync("PatchDeploymentSteps", "TargetId", first);

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);

        var (target, _, state) = await TargetAsync(first);
        Assert.Equal((PatchDeploymentTargetState.Unknown, FleetoDeploymentService.NotStoredMessage, PatchDeploymentState.Completed),
            (target.State, target.Message, state));
        var second = await TargetAsync(other);
        Assert.Equal((PatchDeploymentTargetState.Succeeded, PatchDeploymentState.Completed), (second.Target.State, second.State));
    }

    [Fact]
    public async Task An_endpoint_whose_result_cannot_be_stored_leaves_the_other_endpoints_of_its_deployment_open()
    {
        var first = await DeploymentAsync("fleeto-patch: installed kb:1 Update one\n");
        Guid running;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var endpointId = await db.PatchDeploymentTargets.Where(t => t.Id == first).Select(t => t.EndpointId).SingleAsync();
            var site = await db.Sites.AsNoTracking().SingleAsync(s => db.Endpoints.Any(e => e.Id == endpointId && e.SiteId == s.Id));
            running = await DeploymentAsync("Reading the updates\n", site);
            // One deployment for both: the second installation still runs.
            var target = await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == first);
            var other = await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == running);
            await db.Jobs.Where(j => j.Id == other.JobId).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Running).SetProperty(j => j.CompletedAt, (DateTime?)null).SetProperty(j => j.Result, (JobResult?)null));
            await db.PatchDeploymentTargets.Where(t => t.Id == running).ExecuteDeleteAsync();
            other.DeploymentId = target.DeploymentId;
            db.PatchDeploymentTargets.Add(other);
            await db.SaveChangesAsync();
        }

        await RefuseAsync("PatchDeploymentSteps", "TargetId", first);

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);

        var refused = await TargetAsync(first);
        Assert.Equal((PatchDeploymentTargetState.Unknown, PatchDeploymentState.Running), (refused.Target.State, refused.State));
        Assert.Equal(PatchDeploymentTargetState.Running, (await TargetAsync(running)).Target.State);
    }

    // ----- Alerts and their email -----

    private async Task ChannelAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.NotificationChannels.Add(new NotificationChannel
        {
            Id = Guid.NewGuid(), Name = "Text " + Guid.NewGuid().ToString("N")[..8], Recipients = "text@test.example",
            MinimumSeverity = AlertSeverity.Warning, NotifyOnResolve = true, CreatedAt = Now, UpdatedAt = Now
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A host name of 255 characters whose emoji starts at this position.</summary>
    private static string Hostname(int position) => new string('a', position) + Emoji + new string('b', 253 - position);

    private async Task<List<Alert>> AlertsAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Alerts.AsNoTracking().Where(a => a.EndpointId == endpoint.Id).ToListAsync();
    }

    [Fact]
    public async Task A_host_name_does_not_stop_the_offline_alerts_of_the_others()
    {
        await ChannelAsync();
        var (_, first) = await EndpointAsync(Hostname(246));
        var (_, other) = await EndpointAsync("SRV-OTHER");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == first.Id || e.Id == other.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.IsOnline, false).SetProperty(e => e.LastSeenAt, Now.AddMinutes(-11)));
        }

        await _fixture.EndpointHealth().UpdateOfflineAlertsAsync(CancellationToken.None);

        Assert.Single(await AlertsAsync(first));
        Assert.Single(await AlertsAsync(other));
        await using var check = _fixture.Db.DbFactory.CreateSystem();
        Assert.True(await check.OutboxEmails.AnyAsync(e => e.Subject == new string('a', 246) + "..."));
    }

    [Fact]
    public async Task A_host_name_does_not_stop_the_duplicate_identity_alerts_of_the_others()
    {
        await ChannelAsync();
        var prefix = EndpointEventService.DuplicateIdentityTitle("|").IndexOf('|');
        var (_, first) = await EndpointAsync(Hostname(246 - prefix), EndpointTier.AgentOnly);
        var (_, other) = await EndpointAsync("WS-OTHER", EndpointTier.AgentOnly);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var endpoint in new[] { first, other })
            {
                db.EndpointEvents.Add(new EndpointEvent { ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Kind = EndpointEventKind.DuplicateIdentity, Time = Now });
            }

            await db.SaveChangesAsync();
        }

        while (await _fixture.EndpointEvents().ProcessPendingAsync(CancellationToken.None) > 0)
        {
        }

        Assert.Single(await AlertsAsync(first));
        Assert.Single(await AlertsAsync(other));
    }

    [Fact]
    public async Task The_resolve_of_one_alert_does_not_stop_the_evaluation_of_check_results()
    {
        await ChannelAsync();
        var (_, first) = await EndpointAsync("SRV-RESOLVE");
        var (site, other) = await EndpointAsync("SRV-EVALUATE");
        var gone = await _fixture.CreateCheckAsync(null, CheckType.CpuUsage, 80, 90);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(), ClientId = first.ClientId, EndpointId = first.Id, Kind = AlertKind.Check, CheckDefinitionId = gone.Id,
                Severity = AlertSeverity.Critical, Title = Hostname(247 - "Resolved: ".Length - 1), OpenedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);
        await _fixture.InsertResultAsync(other, cpu, 95);

        await _fixture.CheckEvaluation().RunPassAsync(wideSweep: false, CancellationToken.None);

        Assert.Equal(AlertState.Resolved, Assert.Single(await AlertsAsync(first)).State);
        Assert.Single(await AlertsAsync(other));
    }

    // ----- Vulnerabilities -----

    private async Task<Endpoint> UbuntuAsync(string hostname, string version)
    {
        var (_, endpoint) = await EndpointAsync(hostname);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "linux"));
        db.InventorySnapshots.Add(new InventorySnapshot
        {
            EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ReceivedAt = Now, Hash = "text",
            SoftwareJson = System.Text.Json.JsonSerializer.Serialize(new[] { new { name = "openssl", version, publisher = "", installDate = "", architecture = "amd64", origin = "Ubuntu" } }),
            PackageInfoJson = PackageInventory.Serialize(new PackageState("ubuntu", "24.04", null, null, PackageInventory.Dpkg, [], false, [], false, "ok", null))
        });
        await db.SaveChangesAsync();
        return endpoint;
    }

    private async Task<(Endpoint First, Endpoint Other)> VulnerableAsync(string version)
    {
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.VulnerabilityFeeds.ExecuteDeleteAsync();
            await db.EndpointVulnerabilitySummaries.ExecuteDeleteAsync();
            await db.EndpointVulnerabilities.ExecuteDeleteAsync();
            await db.Endpoints.Where(e => e.OsPlatform == "linux").ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "windows"));
            db.VulnerabilityFeeds.Add(new VulnerabilityFeed { Key = "ubuntu:24.04", Version = 1, LastChangedAt = Now });
            db.VulnerabilityFeedRecords.Add(new VulnerabilityFeedRecord
            {
                Feed = "ubuntu:24.04", Distribution = "ubuntu", Release = "24.04", Package = "openssl", Cve = "CVE-2026-0001", Status = VulnerabilityRecordStatus.NoFix
            });
            await db.SaveChangesAsync();
        }

        return (await UbuntuAsync("LNX-FIRST", version), await UbuntuAsync("LNX-OTHER", "3.0.2"));
    }

    private VulnerabilityMatchService Matcher() =>
        new(_fixture.Db.DbFactory, _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<VulnerabilityMatchService>.Instance);

    [Fact]
    public async Task An_endpoint_that_takes_too_long_to_match_is_put_off_for_an_hour()
    {
        var (first, _) = await VulnerableAsync("3.0.2");
        using var matcher = new VulnerabilityMatchService(_fixture.Db.DbFactory, _fixture.Heartbeat(), _fixture.Db.Time,
            NullLogger<VulnerabilityMatchService>.Instance) { MatchLimit = TimeSpan.Zero };
        Assert.Equal(2, await matcher.MatchDueAsync(CancellationToken.None));
        Assert.Empty(await FindingsAsync(first));

        // Not tried again right away, and the loop goes on.
        Assert.Equal(0, await matcher.MatchDueAsync(CancellationToken.None));
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(2, await matcher.MatchDueAsync(CancellationToken.None));
    }

    private async Task<List<EndpointVulnerability>> FindingsAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.EndpointVulnerabilities.AsNoTracking().Where(v => v.EndpointId == endpoint.Id).ToListAsync();
    }

    [Fact]
    public async Task A_package_version_does_not_stop_the_matching_of_the_others()
    {
        var (first, other) = await VulnerableAsync(new string('1', 199) + Emoji + "1");

        await Matcher().MatchDueAsync(CancellationToken.None);

        Assert.Equal(new string('1', 199), Assert.Single(await FindingsAsync(first)).InstalledVersion);
        Assert.Single(await FindingsAsync(other));
    }

    [Fact]
    public async Task Only_the_newest_ended_findings_of_an_endpoint_are_kept_and_that_is_recorded_once()
    {
        var (first, other) = await VulnerableAsync("3.0.1");
        var matcher = new VulnerabilityMatchService(_fixture.Db.DbFactory, _fixture.Heartbeat(), _fixture.Db.Time,
            NullLogger<VulnerabilityMatchService>.Instance) { MaxEndedFindings = 3 };
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var endpoint in new[] { first, other })
            {
                for (var i = 0; i < 3; i++)
                {
                    db.EndpointVulnerabilities.Add(new EndpointVulnerability
                    {
                        ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Cve = $"CVE-2020-000{i}", Package = "old", InstalledVersion = "1",
                        FirstSeenAt = Now.AddDays(-9), EndedAt = Now.AddDays(-5 + i), EndReason = VulnerabilityEndReason.Fixed
                    });
                }
            }

            await db.SaveChangesAsync();
        }

        for (var round = 0; round < 3; round++)
        {
            // openssl comes and goes on the first endpoint.
            Assert.True(await matcher.MatchDueAsync(CancellationToken.None) > 0);
            _fixture.Db.Time.Advance(VulnerabilityMatchService.RematchGap);
            await using (var db = _fixture.Db.DbFactory.CreateSystem())
            {
                var installed = await db.InventorySnapshots.Where(i => i.EndpointId == first.Id).Select(i => i.SoftwareJson).SingleAsync();
                await db.InventorySnapshots.Where(i => i.EndpointId == first.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.Hash, "gone" + round)
                        .SetProperty(i => i.SoftwareJson, """[{"name": "bash", "version": "5.1-6", "origin": "Ubuntu"}]"""));
                Assert.Equal(1, await matcher.MatchDueAsync(CancellationToken.None));
                await db.InventorySnapshots.Where(i => i.EndpointId == first.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.Hash, "back" + round).SetProperty(i => i.SoftwareJson, installed));
            }

            _fixture.Db.Time.Advance(VulnerabilityMatchService.RematchGap);
        }

        var kept = await FindingsAsync(first);
        Assert.Equal(3, kept.Count);
        Assert.All(kept, v => Assert.Equal("CVE-2026-0001", v.Cve));
        Assert.Equal(3, (await FindingsAsync(other)).Count(v => v.EndedAt is not null));
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Single(await read.AuditEntries.Where(a => a.Action == "endpoint.storage_limit" && a.TargetId == first.Id.ToString()).ToListAsync());
    }

    [Fact]
    public async Task An_endpoint_whose_findings_cannot_be_stored_is_put_off_and_the_others_are_matched()
    {
        var (first, other) = await VulnerableAsync("3.0.1");
        await RefuseAsync("EndpointVulnerabilities", "EndpointId", first.Id);
        var matcher = Matcher();

        await matcher.MatchDueAsync(CancellationToken.None);

        Assert.Empty(await FindingsAsync(first));
        Assert.Single(await FindingsAsync(other));
        // Put off, not tried again every minute; after the wait it is.
        Assert.Equal(0, await matcher.MatchDueAsync(CancellationToken.None));
        await SqlAsync("""DROP TRIGGER test_refuse ON "EndpointVulnerabilities" """);
        _fixture.Db.Time.Advance(VulnerabilityMatchService.RetryAfterFailure + TimeSpan.FromMinutes(1));
        Assert.Equal(1, await matcher.MatchDueAsync(CancellationToken.None));
        Assert.Single(await FindingsAsync(first));
    }

    // ----- Folder growth -----

    private async Task<(Endpoint Endpoint, CheckDefinition Check)> GrowingAsync(string hostname, string folder)
    {
        var (site, endpoint) = await EndpointAsync(hostname);
        var check = await _fixture.CreateCheckAsync(site, CheckType.FolderGrowth, 10, 50, parameters: """{"drive":"*","period_days":"7"}""");
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        foreach (var (at, gigabytes) in new[] { (Now.AddDays(-7), 10L), (Now, 60L) })
        {
            db.StorageScans.Add(new StorageScan
            {
                Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, AgentScanId = Guid.NewGuid(), Volume = "/", Filesystem = "ext4",
                TotalBytes = 1L << 40, FreeBytes = 1L << 39, ReceivedAt = at, Method = StorageScanMethod.Walk, Complete = true, FilesJson = "[]",
                FoldersJson = StorageRules.SerializeFolders([new StorageFolderEntry("/", gigabytes << 30, 0, 0), new StorageFolderEntry(folder, gigabytes << 30, 0, 0)])
            });
        }

        await db.SaveChangesAsync();
        return (endpoint, check);
    }

    private async Task<List<CheckResult>> ResultsAsync(Endpoint endpoint, CheckDefinition check)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.CheckResults.AsNoTracking().Where(r => r.EndpointId == endpoint.Id && r.CheckDefinitionId == check.Id).ToListAsync();
    }

    [Fact]
    public async Task A_folder_path_does_not_stop_the_folder_growth_results_of_the_others()
    {
        var before = StorageRules.GrowthDetail(new StorageGrowth(50L << 30, 7, "|", 50L << 30)).IndexOf('|');
        var (first, firstCheck) = await GrowingAsync("SRV-PATH", "/" + new string('a', 999 - before - 1) + Emoji + "b");
        var (other, otherCheck) = await GrowingAsync("SRV-OTHER", "/srv");

        await _fixture.StorageScans().EvaluateNewScansAsync(CancellationToken.None);

        Assert.Equal(999, Assert.Single(await ResultsAsync(first, firstCheck)).Detail.Length);
        Assert.Single(await ResultsAsync(other, otherCheck));
    }

    [Fact]
    public async Task A_folder_growth_result_that_cannot_be_stored_does_not_hold_back_the_others()
    {
        var (first, firstCheck) = await GrowingAsync("SRV-REFUSED", "/srv");
        var (other, otherCheck) = await GrowingAsync("SRV-OTHER", "/srv");
        await RefuseAsync("CheckResults", "EndpointId", first.Id);
        var service = _fixture.StorageScans();

        await service.EvaluateNewScansAsync(CancellationToken.None);
        await service.EvaluateNewScansAsync(CancellationToken.None);

        Assert.Empty(await ResultsAsync(first, firstCheck));
        Assert.Single(await ResultsAsync(other, otherCheck));
    }

    // ----- Tasks -----

    private AutomationTaskService Tasks() =>
        new(_fixture.Db.DbFactory, _fixture.Db.Bus, new AlertNotificationService(_fixture.Db.Time), _fixture.Db.Licenses, _fixture.Heartbeat(), _fixture.Db.Time,
            NullLogger<AutomationTaskService>.Instance);

    /// <summary>Two endpoints whose task job ended as failed with this error; the task alerts on failure.</summary>
    private async Task<(Endpoint First, Endpoint Other)> FailedTasksAsync(string error)
    {
        var endpoints = new List<Endpoint>();
        foreach (var name in new[] { "SRV-TASK-1", "SRV-TASK-2" })
        {
            var (site, endpoint) = await EndpointAsync(name);
            await _fixture.Db.CreateTaskAsync(site, t =>
            {
                (t.ScheduleKind, t.StartDate, t.StartMinute, t.RepeatMinutes, t.AlertOnFailure) = (TaskScheduleKind.Daily, t.StartDate.AddDays(-1), 0, 15, true);
            });
            endpoints.Add(endpoint);
        }

        var service = Tasks();
        await service.StartRunsAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(16));
        await service.StartRunsAsync(CancellationToken.None);
        await service.StartJobsAsync(CancellationToken.None);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        foreach (var endpoint in endpoints)
        {
            var job = await db.Jobs.SingleAsync(j => j.EndpointId == endpoint.Id);
            (job.Signature, job.State, job.Result, job.CompletedAt) = (new byte[64], JobState.Failed, JobResult.FailedToStart, Now);
            job.Error = endpoint == endpoints[0] ? error : "The script could not start.";
        }

        await db.SaveChangesAsync();
        return (endpoints[0], endpoints[1]);
    }

    private async Task<AutomationTaskRunTarget> RunTargetAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.AutomationTaskRunTargets.AsNoTracking().SingleAsync(t => t.EndpointId == endpoint.Id && t.JobId != null);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    public async Task The_error_of_a_task_job_does_not_stop_the_tasks_of_the_others(string start)
    {
        // The name of the task decides where the cut falls, so both the even and the odd position are tried.
        var (first, other) = await FailedTasksAsync(start + string.Concat(Enumerable.Repeat(Emoji, 480)));

        await Tasks().FollowOutcomesAsync(CancellationToken.None);

        Assert.NotNull((await RunTargetAsync(first)).OutcomeHandledAt);
        Assert.Single(await AlertsAsync(first));
        Assert.Single(await AlertsAsync(other));
    }

    [Fact]
    public async Task A_task_outcome_that_cannot_be_stored_ends_the_run_and_the_others_are_handled()
    {
        var (first, other) = await FailedTasksAsync("The script could not start.");
        await RefuseAsync("Alerts", "EndpointId", first.Id);

        await Tasks().FollowOutcomesAsync(CancellationToken.None);

        var target = await RunTargetAsync(first);
        Assert.Equal((TaskTargetOutcome.Failed, AutomationTaskService.NotStoredReason), (target.Outcome!.Value, target.Reason));
        Assert.NotNull(target.OutcomeHandledAt);
        Assert.Single(await AlertsAsync(other));
    }

    // ----- Installing the Action1 agent -----

    private Action1AgentInstallService Installs() =>
        new(_fixture.Db.DbFactory, _fixture.Db.Bus, new AlertNotificationService(_fixture.Db.Time), _fixture.Db.Licenses,
            _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<Action1AgentInstallService>.Instance);

    /// <summary>Endpoints of clients mapped to Action1 whose installation of the agent failed; the first with this error.</summary>
    private async Task<List<Endpoint>> FailedInstallsAsync(string error, int count = 2)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.Integrations.RemoveRange(await db.Integrations.ToListAsync());
        await db.SaveChangesAsync();
        var integration = new Integration
        {
            Id = Guid.NewGuid(), Type = IntegrationType.Action1, Region = Action1Region.Europe, CredentialName = "text@action1.com", Enabled = true,
            CreatedAt = Now, UpdatedAt = Now
        };
        integration.EncryptedCredentials = IntegrationCredentials.Protect(_fixture.Db.SecretProtector, integration.Id, new Action1Credentials(integration.CredentialName, "secret"));
        db.Integrations.Add(integration);
        var endpoints = new List<Endpoint>();
        for (var i = 0; i < count; i++)
        {
            var (_, endpoint) = await EndpointAsync("SRV-ACTION1-" + i);
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = endpoint.ClientId, ExternalTenantId = "org-" + endpoint.ClientId,
                ExternalTenantName = "Org", CreatedAt = Now
            });
            db.Jobs.Add(new Job
            {
                Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = Guid.NewGuid(), Type = JobType.Action1Agent,
                ScriptName = Action1AgentInstall.JobName, CreatedAt = Now, ValidUntil = Now.AddHours(1), InitiatedByUserId = Guid.NewGuid(), InitiatedByName = "Tech",
                State = JobState.Failed, Signature = new byte[64], Result = JobResult.FailedToStart, Error = i == 0 ? error : "Not enough disk space.", CompletedAt = Now
            });
            endpoints.Add(endpoint);
        }

        await db.SaveChangesAsync();
        return endpoints;
    }

    private async Task<Action1AgentInstallState?> InstallStateAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Action1AgentInstallStates.AsNoTracking().SingleOrDefaultAsync(s => s.EndpointId == endpoint.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    public async Task The_error_of_an_Action1_installation_does_not_stop_the_installations_of_the_others(string start)
    {
        var endpoints = await FailedInstallsAsync(start + string.Concat(Enumerable.Repeat(Emoji, 499)));

        await Installs().RunAsync(CancellationToken.None);

        Assert.All(endpoints, e => Assert.Equal(Action1AgentStatus.Failed, InstallStateAsync(e).GetAwaiter().GetResult()?.Status));
    }

    [Fact]
    public async Task An_Action1_state_that_cannot_be_stored_is_put_off_and_the_others_are_followed()
    {
        var endpoints = await FailedInstallsAsync("Not enough disk space.", count: 5);
        await RefuseAsync("Action1AgentInstallStates", "EndpointId", endpoints[0].Id);
        var service = Installs();

        await service.RunAsync(CancellationToken.None);

        Assert.Null(await InstallStateAsync(endpoints[0]));
        foreach (var endpoint in endpoints.Skip(1))
        {
            var state = await InstallStateAsync(endpoint);
            Assert.Equal((Action1AgentStatus.Failed, 1), (state!.Status, state.Attempts));
        }

        await SqlAsync("""DROP TRIGGER test_refuse ON "Action1AgentInstallStates" """);
        await service.RunAsync(CancellationToken.None);
        Assert.Null(await InstallStateAsync(endpoints[0]));
        _fixture.Db.Time.Advance(Action1AgentInstallService.RetryAfterFailure + TimeSpan.FromMinutes(1));
        await service.RunAsync(CancellationToken.None);
        Assert.NotNull(await InstallStateAsync(endpoints[0]));
    }

    // ----- Missing updates -----

    private async Task<(Endpoint Endpoint, CheckDefinition Check)> ScannedAsync(string hostname, params string[] names)
    {
        var (site, endpoint) = await EndpointAsync(hostname);
        var check = await _fixture.CreateCheckAsync(site, CheckType.MissingUpdates, 1, 30, parameters: """{"severity":"any"}""");
        var released = DateOnly.FromDateTime(Now).AddDays(-10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, "Ubuntu 24.04.4 LTS").SetProperty(e => e.AgentVersion, PatchScanRules.MinimumAgentVersion));
        db.InventorySnapshots.Add(new InventorySnapshot { EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ReceivedAt = Now, Hash = "h" });
        db.PatchScans.Add(new PatchScan
        {
            Id = Guid.CreateVersion7(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, AgentScanId = Guid.NewGuid(), ReceivedAt = Now, Tool = "apt",
            UpdateCount = names.Length, AgentVersion = PatchScanRules.MinimumAgentVersion,
            UpdatesJson = PatchScanRules.Serialize([.. names.Select((n, i) =>
                new PatchScanUpdate($"id{i}", n, "2.0", "1.0", false, "jammy", string.Empty, string.Empty, false, false))])
        });
        // First seen ten days ago, so the updates are over the threshold of the check.
        for (var i = 0; i < names.Length; i++)
        {
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = $"id{i}", Name = names[i], Version = "2.0",
                FirstSeenAt = Now.AddDays(-10), UpdatedAt = Now
            });
        }

        await db.SaveChangesAsync();
        return (endpoint, check);
    }

    [Fact]
    public async Task The_names_of_updates_do_not_drop_the_missing_updates_results_of_the_others()
    {
        // Both positions of the cut, so one of the two falls inside a character.
        var (first, firstCheck) = await ScannedAsync("LNX-NAMES-1", [.. Enumerable.Range(0, 5).Select(i => $"{i}" + string.Concat(Enumerable.Repeat(Emoji, 120)))]);
        var (second, secondCheck) = await ScannedAsync("LNX-NAMES-2", [.. Enumerable.Range(0, 5).Select(i => (i == 0 ? "00" : $"{i}") + string.Concat(Enumerable.Repeat(Emoji, 120)))]);
        var (other, otherCheck) = await ScannedAsync("LNX-OTHER", "curl");

        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        Assert.Single(await ResultsAsync(first, firstCheck));
        Assert.Single(await ResultsAsync(second, secondCheck));
        Assert.Single(await ResultsAsync(other, otherCheck));
    }

    [Fact]
    public async Task A_missing_updates_result_that_cannot_be_stored_does_not_drop_the_others()
    {
        var (first, firstCheck) = await ScannedAsync("LNX-REFUSED", "curl");
        var (other, otherCheck) = await ScannedAsync("LNX-OTHER", "curl");
        await RefuseAsync("CheckResults", "EndpointId", first.Id);

        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        Assert.Empty(await ResultsAsync(first, firstCheck));
        Assert.Single(await ResultsAsync(other, otherCheck));
    }
}
