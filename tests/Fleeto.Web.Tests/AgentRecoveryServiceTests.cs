using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Recover agent and roll an agent update out again (0.9.0): a recovery is a job for the service the other one runs, offered only where
/// that service is online and new enough, on managed endpoints, at most 3 a minute; a roll-out again is for users with Agent updates,
/// skips endpoints that run the release, refuses a paused release and is audited per endpoint.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class AgentRecoveryServiceTests
{
    private readonly WebFixture _fixture;

    public AgentRecoveryServiceTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private AgentRecoveryService Recovery => _fixture.Services.GetRequiredService<AgentRecoveryService>();

    private AgentUpdateService Updates => _fixture.Services.GetRequiredService<AgentUpdateService>();

    private async Task<Endpoint> EndpointAsync(EndpointTier tier = EndpointTier.Managed, string version = "0.9.0-alpha.14", bool agentOnline = true,
        bool watchdogOnline = true)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, tier, "WS-RECOVER");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.AgentVersion, version).SetProperty(e => e.WatchdogVersion, version)
            .SetProperty(e => e.IsOnline, agentOnline).SetProperty(e => e.WatchdogOnline, watchdogOnline));
        return endpoint;
    }

    [Fact]
    public async Task A_recovery_is_a_job_for_the_other_service_and_is_limited_to_three_a_minute()
    {
        var endpoint = await EndpointAsync();
        var technician = WebFixtureBase.Technician();

        var options = (await Recovery.GetOptionsAsync(technician, endpoint.Id)).Value!;
        Assert.Null(options.AgentProblem);
        Assert.Null(options.WatchdogProblem);

        var jobId = (await Recovery.RecoverAsync(technician, endpoint.Id, AgentComponent.Agent)).Value;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
            Assert.Equal(JobType.RecoverAgent, job.Type);
            Assert.Equal(JobState.PendingSignature, job.State);
            Assert.True(job.ValidUntil <= job.CreatedAt + AgentRecoveryRules.Validity);
            Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == jobId && r.Kind == SigningRequestKind.Job));
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.JobCreated && a.TargetId == jobId.ToString()));
        }

        // One on its way per service.
        Assert.False((await Recovery.RecoverAsync(technician, endpoint.Id, AgentComponent.Agent)).Success);
        Assert.True((await Recovery.RecoverAsync(technician, endpoint.Id, AgentComponent.Watchdog)).Success);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.EndpointId == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Cancelled));
        }

        Assert.True((await Recovery.RecoverAsync(technician, endpoint.Id, AgentComponent.Agent)).Success);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.EndpointId == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Cancelled));
        }

        var fourth = await Recovery.RecoverAsync(technician, endpoint.Id, AgentComponent.Watchdog);
        Assert.False(fourth.Success);
        Assert.Contains("3 times in the last minute", fourth.Problem);
    }

    [Fact]
    public async Task A_recovery_is_offered_only_where_the_other_service_can_do_it()
    {
        var technician = WebFixtureBase.Technician();
        var watchdogOffline = await EndpointAsync(watchdogOnline: false);
        var options = (await Recovery.GetOptionsAsync(technician, watchdogOffline.Id)).Value!;
        Assert.NotNull(options.AgentProblem);
        Assert.Null(options.WatchdogProblem);
        Assert.False((await Recovery.RecoverAsync(technician, watchdogOffline.Id, AgentComponent.Agent)).Success);

        var old = await EndpointAsync(version: "0.9.0-alpha.13");
        options = (await Recovery.GetOptionsAsync(technician, old.Id)).Value!;
        Assert.NotNull(options.AgentProblem);
        Assert.NotNull(options.WatchdogProblem);

        var agentOnly = await EndpointAsync(EndpointTier.AgentOnly);
        Assert.False((await Recovery.GetOptionsAsync(technician, agentOnly.Id)).Success);
        Assert.False((await Recovery.RecoverAsync(technician, agentOnly.Id, AgentComponent.Watchdog)).Success);

        var readOnly = WebFixtureBase.CallerWith(Infrastructure.Data.SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.False((await Recovery.RecoverAsync(readOnly, watchdogOffline.Id, AgentComponent.Watchdog)).Success);
    }

    [Fact]
    public async Task A_release_is_rolled_out_again_to_the_endpoints_behind_it_by_users_with_agent_updates()
    {
        var version = "9.7." + Random.Shared.Next(1000, 99999);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AgentReleases.Where(r => r.IsCurrent).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsCurrent, false));
            db.AgentReleases.Add(new AgentRelease { Version = version, ManifestSha256 = new string('a', 64), InstalledAt = _fixture.Database.Time.GetUtcNow().UtcDateTime, IsCurrent = true });
            await db.SaveChangesAsync();
        }

        var behind = await EndpointAsync(EndpointTier.AgentOnly, version: "0.9.0-alpha.11");
        var current = await EndpointAsync(version: version);

        Assert.False((await Updates.RetryAsync(WebFixtureBase.Technician(), [behind.Id])).Success);
        var result = await Updates.RetryAsync(WebFixtureBase.Admin(), [behind.Id, current.Id]);
        Assert.Equal(1, result.Value);
        Assert.False((await Updates.RetryAsync(WebFixtureBase.Admin(), [current.Id])).Success);
        Assert.Contains(behind.Id.ToString(), _fixture.Database.Bus.PayloadsFor(NotificationChannels.AgentUpdateRetries));

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var retry = await db.AgentUpdateRetries.AsNoTracking().SingleAsync(r => r.EndpointId == behind.Id);
            Assert.Equal(version, retry.Version);
            Assert.False(await db.AgentUpdateRetries.AnyAsync(r => r.EndpointId == current.Id));
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.AgentReleaseRetried && a.TargetId == behind.Id.ToString()));
            await db.AgentReleases.Where(r => r.Version == version).ExecuteUpdateAsync(s => s.SetProperty(r => r.PausedAt, _fixture.Database.Time.GetUtcNow().UtcDateTime));
        }

        Assert.False((await Updates.RetryAsync(WebFixtureBase.Admin(), [behind.Id])).Success);
    }
}

/// <summary>Every job type has a value in the public API, so listing jobs never fails on one (0.9.0: patch installations did).</summary>
public sealed class ApiJobTypeTests
{
    [Fact]
    public void Every_job_type_has_a_public_api_value_documented_in_api_md()
    {
        var api = File.ReadAllText(Path.Combine(RepositoryRoot(), "MD-Files", "API.md"));
        foreach (var type in Enum.GetValues<JobType>())
        {
            var value = Fleeto.Web.Api.PublicApiQueries.ApiJobType(type);
            Assert.Contains($"`{value}`", api);
        }
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
