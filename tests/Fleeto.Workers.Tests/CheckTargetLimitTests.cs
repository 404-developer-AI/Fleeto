using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Workers.Checks;
using Fleeto.Workers.Options;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Tests;

/// <summary>
/// What one endpoint can make check evaluation keep and do has a limit: the targets of a check, the rounds of a pass and the alerts
/// resolved in one transaction. None of them holds up the other endpoints.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class CheckTargetLimitTests
{
    private const string AllDrives = """{"drive":"*"}""";
    private readonly WorkersFixture _fixture;

    public CheckTargetLimitTests(WorkersFixture fixture) => _fixture = fixture;

    private async Task<(Site Site, Endpoint Endpoint)> ManagedEndpointAsync()
    {
        await _fixture.Db.LoadTestLicenseAsync(1000);
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        return (site, await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-LIMIT", EndpointClass.Server));
    }

    private async Task InsertAsync(Endpoint endpoint, CheckDefinition check, IEnumerable<string> targets, double value)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.CheckResults.AddRange(targets.Select(target => new CheckResult
        {
            Time = _fixture.Now, AgentTime = _fixture.Now, ClientId = endpoint.ClientId, EndpointId = endpoint.Id,
            CheckDefinitionId = check.Id, Target = target, Value = value, ConfigVersion = 1
        }));
        await db.SaveChangesAsync();
    }

    private static IEnumerable<string> Drives(int count, string prefix = "/mnt/") => Enumerable.Range(0, count).Select(i => $"{prefix}{i:000}");

    private async Task<List<CheckState>> StatesAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.CheckStates.AsNoTracking().Where(s => s.EndpointId == endpoint.Id).ToListAsync();
    }

    private async Task<List<Alert>> OpenAlertsAsync(Endpoint endpoint)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Alerts.AsNoTracking().Where(a => a.EndpointId == endpoint.Id && a.State != AlertState.Resolved).ToListAsync();
    }

    [Fact]
    public async Task A_check_keeps_at_most_100_targets_of_an_endpoint_and_says_so_once_a_day()
    {
        var (site, endpoint) = await ManagedEndpointAsync();
        var disk = await _fixture.CreateCheckAsync(site, CheckType.DiskFree, 15, 5, parameters: AllDrives);
        var evaluation = _fixture.CheckEvaluation();

        await InsertAsync(endpoint, disk, Drives(130), 1);
        await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);
        await InsertAsync(endpoint, disk, Drives(130, "/more/"), 1);
        await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);

        Assert.Equal(Drives(100), (await StatesAsync(endpoint)).Select(s => s.Target).Order(StringComparer.Ordinal));
        Assert.Equal(100, (await OpenAlertsAsync(endpoint)).Count);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(100, await db.CheckResultsHourly.CountAsync(r => r.EndpointId == endpoint.Id));
        Assert.Equal(100, await db.CheckResultsDaily.CountAsync(r => r.EndpointId == endpoint.Id));
        var audit = Assert.Single(await db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == AuditActions.EndpointStorageLimit && a.TargetId == endpoint.Id.ToString()).ToListAsync());
        Assert.Equal(endpoint.ClientId, audit.ClientId);

        // The targets it knows go on as before.
        await InsertAsync(endpoint, disk, ["/mnt/007"], 60);
        await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);
        Assert.Equal(CheckStatus.Ok, (await StatesAsync(endpoint)).Single(s => s.Target == "/mnt/007").Status);
    }

    [Fact]
    public async Task A_check_with_one_target_keeps_one_state_and_still_counts_every_result()
    {
        var (site, endpoint) = await ManagedEndpointAsync();
        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);

        await InsertAsync(endpoint, cpu, ["", "a", "b", "c"], 95);
        await _fixture.CheckEvaluation().EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);

        var state = Assert.Single(await StatesAsync(endpoint));
        Assert.Equal((string.Empty, 4), (state.Target, state.ConsecutiveNonOk));
        Assert.Single(await OpenAlertsAsync(endpoint));
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(4, (await db.CheckResultsHourly.AsNoTracking().SingleAsync(r => r.EndpointId == endpoint.Id)).ValueCount);
    }

    [Fact]
    public async Task A_changed_check_with_one_target_goes_on_under_its_new_target()
    {
        var (site, endpoint) = await ManagedEndpointAsync();
        var ping = await _fixture.CreateCheckAsync(site, CheckType.Ping, null, null, parameters: """{"host":"10.0.0.1"}""");
        var evaluation = _fixture.CheckEvaluation();
        await InsertAsync(endpoint, ping, ["10.0.0.1"], -1);
        await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);
        Assert.Single(await OpenAlertsAsync(endpoint));

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.CheckDefinitions.Where(d => d.Id == ping.Id).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.ParametersJson, """{"host":"10.0.0.2"}""").SetProperty(d => d.UpdatedAt, _fixture.Now));
        }

        // A result measured before the agent got the change still arrives after it.
        _fixture.Db.Time.Advance(TimeSpan.FromSeconds(5));
        await InsertAsync(endpoint, ping, ["10.0.0.1", "10.0.0.2"], 3);
        await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);

        Assert.Equal("10.0.0.2", Assert.Single(await StatesAsync(endpoint)).Target);
        Assert.Empty(await OpenAlertsAsync(endpoint));
    }

    [Fact]
    public async Task An_endpoint_with_many_results_waits_for_its_turn_after_a_number_of_rounds()
    {
        var (site, busy) = await ManagedEndpointAsync();
        var other = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-OTHER", EndpointClass.Server);
        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);
        await InsertAsync(busy, cpu, Enumerable.Repeat(string.Empty, 50), 95);
        await InsertAsync(other, cpu, [string.Empty], 95);
        var evaluation = _fixture.CheckEvaluation(new CheckEvaluationOptions { BatchSize = 2, Parallelism = 2 });

        evaluation.Enqueue(busy.Id);
        await evaluation.ProcessQueueAsync(CancellationToken.None);
        Assert.Equal(20, Assert.Single(await StatesAsync(busy)).ConsecutiveNonOk);

        // Queued while the busy endpoint was not done: evaluated in the next pass, and nothing of the busy one is lost.
        evaluation.Enqueue(other.Id);
        await evaluation.ProcessQueueAsync(CancellationToken.None);
        Assert.Single(await StatesAsync(other));
        Assert.Equal(40, Assert.Single(await StatesAsync(busy)).ConsecutiveNonOk);
        await evaluation.ProcessQueueAsync(CancellationToken.None);
        Assert.Equal(50, Assert.Single(await StatesAsync(busy)).ConsecutiveNonOk);
    }

    [Fact]
    public async Task Alerts_that_no_longer_apply_are_resolved_in_batches()
    {
        var (site, endpoint) = await ManagedEndpointAsync();
        var disk = await _fixture.CreateCheckAsync(site, CheckType.DiskFree, 15, 5, parameters: AllDrives);
        var evaluation = _fixture.CheckEvaluation(new CheckEvaluationOptions { CleanupBatchSize = 2 });
        await InsertAsync(endpoint, disk, Drives(5), 1);
        await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.CheckDefinitions.Where(d => d.Id == disk.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Enabled, false));

        await evaluation.ResolveStaleAlertsAsync(CancellationToken.None);

        Assert.Empty(await OpenAlertsAsync(endpoint));
        var transactions = await db.Database
            .SqlQuery<int>($"""SELECT count(DISTINCT a.xmin::text)::int AS "Value" FROM "Alerts" a WHERE a."EndpointId" = {endpoint.Id}""")
            .SingleAsync();
        Assert.True(transactions >= 3, $"5 alerts were resolved in {transactions} transaction(s)");
    }

    [Fact]
    public async Task A_clean_up_that_fails_does_not_stop_the_evaluation()
    {
        var (site, stale) = await ManagedEndpointAsync();
        var other = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-OTHER", EndpointClass.Server);
        var disk = await _fixture.CreateCheckAsync(site, CheckType.DiskFree, 15, 5, parameters: AllDrives);
        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);
        var evaluation = _fixture.CheckEvaluation();
        await InsertAsync(stale, disk, ["C:"], 1);
        await evaluation.EvaluateEndpointAsync(stale.Id, CancellationToken.None);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.CheckDefinitions.Where(d => d.Id == disk.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Enabled, false));
        await InsertAsync(other, cpu, [string.Empty], 95);
#pragma warning disable EF1002 // Trigger DDL takes no parameters; the only value is the id of the test endpoint.
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE FUNCTION test_refuse_cleanup() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'clean-up refused'; END $$;
            CREATE TRIGGER "TR_Test_RefuseCleanup" BEFORE UPDATE ON "Alerts" FOR EACH ROW
              WHEN (OLD."EndpointId" = '{stale.Id}') EXECUTE FUNCTION test_refuse_cleanup();
            """);
#pragma warning restore EF1002
        try
        {
            await evaluation.RunPassAsync(wideSweep: false, CancellationToken.None);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER "TR_Test_RefuseCleanup" ON "Alerts"; DROP FUNCTION test_refuse_cleanup();""");
        }

        Assert.Single(await OpenAlertsAsync(other));
        Assert.Single(await OpenAlertsAsync(stale));
        await evaluation.RunPassAsync(wideSweep: false, CancellationToken.None);
        Assert.Empty(await OpenAlertsAsync(stale));
    }

    [Fact]
    public async Task An_endpoint_whose_checks_flap_all_day_keeps_the_alert_open_and_still_opens_a_new_one()
    {
        var (site, endpoint) = await ManagedEndpointAsync();
        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);
        var memory = await _fixture.CreateCheckAsync(site, CheckType.MemoryUsage, 80, 90);
        var evaluation = _fixture.CheckEvaluation();
        async Task<int> AlertsOfAsync(CheckDefinition check)
        {
            await using var context = _fixture.Db.DbFactory.CreateSystem();
            return await context.Alerts.CountAsync(a => a.EndpointId == endpoint.Id && a.CheckDefinitionId == check.Id);
        }

        async Task ReportAsync(CheckDefinition check, params double[] values)
        {
            await using (var context = _fixture.Db.DbFactory.CreateSystem())
            {
                foreach (var value in values)
                {
                    context.CheckResults.Add(new CheckResult
                    {
                        Time = _fixture.Now, AgentTime = _fixture.Now, ClientId = endpoint.ClientId, EndpointId = endpoint.Id,
                        CheckDefinitionId = check.Id, Value = value, ConfigVersion = 1
                    });
                    await context.SaveChangesAsync();
                }
            }

            await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);
        }

        for (var round = 0; round < 5; round++)
        {
            await ReportAsync(cpu, Enumerable.Range(0, 200).Select(i => i % 2 == 0 ? 95d : 10d).ToArray());
        }

        Assert.Equal(CheckAlertLimits.MaxPerEndpoint, await AlertsOfAsync(cpu));
        var kept = Assert.Single(await OpenAlertsAsync(endpoint));
        Assert.EndsWith(CheckAlertLimits.KeptOpenNote, kept.Detail);
        Assert.True(kept.Detail.Length <= 2000);

        // A problem nobody saw yet opens at once, and its first alert resolves as always.
        await ReportAsync(memory, 95);
        Assert.Equal(2, (await OpenAlertsAsync(endpoint)).Count);
        await ReportAsync(memory, 10);
        Assert.Equal(kept.Id, Assert.Single(await OpenAlertsAsync(endpoint)).Id);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var audit = Assert.Single(await db.AuditEntries.AsNoTracking()
                .Where(a => a.Action == AuditActions.EndpointStorageLimit && a.TargetId == endpoint.Id.ToString()).ToListAsync());
            Assert.Contains("check alerts", audit.DetailsJson);
        }

        // A day later the next OK result resolves it, without the note.
        _fixture.Db.Time.Advance(CheckAlertLimits.Window + TimeSpan.FromMinutes(5));
        await ReportAsync(cpu, 10);
        Assert.Empty(await OpenAlertsAsync(endpoint));
        await using var after = _fixture.Db.DbFactory.CreateSystem();
        Assert.DoesNotContain("keeps this one open", (await after.Alerts.AsNoTracking().SingleAsync(a => a.Id == kept.Id)).Detail);
    }

    [Fact]
    public async Task An_alert_that_goes_up_and_down_all_day_stops_at_its_worst_severity()
    {
        var (site, endpoint) = await ManagedEndpointAsync();
        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);
        await _fixture.InsertResultAsync(endpoint, cpu, 85);
        var evaluation = _fixture.CheckEvaluation();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            for (var i = 0; i < 700; i++)
            {
                db.CheckResults.Add(new CheckResult
                {
                    Time = _fixture.Now, AgentTime = _fixture.Now, ClientId = endpoint.ClientId, EndpointId = endpoint.Id, CheckDefinitionId = cpu.Id,
                    Value = i % 2 == 0 ? 95 : 85, ConfigVersion = 1
                });
                await db.SaveChangesAsync();
            }
        }

        await evaluation.EvaluateEndpointAsync(endpoint.Id, CancellationToken.None);

        // The last result is a warning; without the limit the alert would be one again.
        Assert.Equal(AlertSeverity.Critical, Assert.Single(await OpenAlertsAsync(endpoint)).Severity);
    }
}
