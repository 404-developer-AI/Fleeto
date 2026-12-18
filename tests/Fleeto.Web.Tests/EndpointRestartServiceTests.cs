using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Restart now and Restart later (0.9.0): managed endpoints only, for users who may restart endpoints and reach the endpoint; one open plan
/// per endpoint, shown in the endpoint list until it is cancelled or carried out.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class EndpointRestartServiceTests
{
    private readonly WebFixture _fixture;

    public EndpointRestartServiceTests(WebFixture fixture) => _fixture = fixture;

    private EndpointRestartService Restarts => _fixture.Services.GetRequiredService<EndpointRestartService>();

    private DateTime Now => _fixture.Database.Time.GetUtcNow().UtcDateTime;

    private async Task<Endpoint> EndpointAsync(EndpointTier tier = EndpointTier.Managed, bool online = true, string version = RestartRules.ImmediateAgentVersion)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var endpoint = await _fixture.Database.CreateEndpointAsync(await _fixture.Database.CreateSiteAsync(client.Id), tier, "SRV-RESTART");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.AgentVersion, version).SetProperty(e => e.IsOnline, online));
        return endpoint;
    }

    [Fact]
    public async Task Restart_now_is_a_short_lived_job_and_only_one_at_a_time()
    {
        var endpoint = await EndpointAsync();
        var technician = WebFixtureBase.Technician();

        var result = await Restarts.RestartNowAsync(technician, endpoint.Id);

        Assert.True(result.Success, result.Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == result.Value);
        Assert.Equal((JobType.Restart, JobState.PendingSignature, technician.UserId), (job.Type, job.State, job.InitiatedByUserId));
        Assert.True(job.ValidUntil <= job.CreatedAt + RestartRules.NowValidity);
        Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == job.Id));
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.JobCreated && a.TargetId == job.Id.ToString()));
        Assert.False((await Restarts.RestartNowAsync(technician, endpoint.Id)).Success);
    }

    [Fact]
    public async Task A_restart_is_refused_without_permission_access_tier_or_connection()
    {
        var technician = WebFixtureBase.Technician();
        var endpoint = await EndpointAsync();
        var offline = await EndpointAsync(online: false);
        var agentOnly = await EndpointAsync(EndpointTier.AgentOnly);
        var readOnly = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);

        Assert.False((await Restarts.RestartNowAsync(readOnly, endpoint.Id)).Success);
        Assert.False((await Restarts.PlanAsync(readOnly, endpoint.Id, Now.AddHours(1))).Success);
        Assert.False((await Restarts.RestartNowAsync(technician, agentOnly.Id)).Success);
        Assert.False((await Restarts.PlanAsync(technician, agentOnly.Id, Now.AddHours(1))).Success);
        Assert.False((await Restarts.RestartNowAsync(technician, offline.Id)).Success);
        Assert.NotNull((await Restarts.GetOptionsAsync(technician, offline.Id)).Value!.NowProblem);
        // An endpoint that is offline now can be planned.
        Assert.True((await Restarts.PlanAsync(technician, offline.Id, Now.AddHours(1))).Success);
    }

    [Fact]
    public async Task A_planned_restart_is_shown_until_it_is_cancelled_and_there_is_one_per_endpoint()
    {
        var endpoint = await EndpointAsync();
        var technician = WebFixtureBase.Technician();
        var at = Now.AddHours(3);

        Assert.False((await Restarts.PlanAsync(technician, endpoint.Id, Now.AddMinutes(-1))).Success);
        Assert.False((await Restarts.PlanAsync(technician, endpoint.Id, Now + RestartRules.MaxPlanAhead + TimeSpan.FromHours(1))).Success);
        Assert.True((await Restarts.PlanAsync(technician, endpoint.Id, at)).Success);
        Assert.False((await Restarts.PlanAsync(technician, endpoint.Id, at.AddHours(1))).Success);

        var shown = await ShownAsync(endpoint);
        Assert.Equal((EndpointRestartState.Planned, technician.Name), (shown!.State, shown.RequestedByName));
        Assert.Equal(at, shown.DueAt, TimeSpan.FromMilliseconds(1));
        var detail = await _fixture.Services.GetRequiredService<EndpointService>().GetAsync(technician, endpoint.Id);
        Assert.Equal(shown.Id, detail!.PlannedRestart!.Id);

        // Somebody without access to this endpoint neither sees nor cancels it.
        var other = await EndpointAsync();
        var outsider = WebFixtureBase.CallerWith(new RestrictedClientScope([other.ClientId]), FleetoRoles.Technician);
        Assert.False((await Restarts.CancelAsync(outsider, shown.Id)).Success);

        Assert.True((await Restarts.CancelAsync(technician, shown.Id)).Success);
        Assert.Null(await ShownAsync(endpoint));
        Assert.False((await Restarts.CancelAsync(technician, shown.Id)).Success);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var audit = await db.AuditEntries.Where(a => a.TargetId == endpoint.Id.ToString()).Select(a => a.Action).ToListAsync();
        Assert.Contains(AuditActions.EndpointRestartPlanned, audit);
        Assert.Contains(AuditActions.EndpointRestartCancelled, audit);
    }

    [Fact]
    public async Task A_started_restart_cannot_be_cancelled_and_a_failed_one_makes_way_for_a_new_one()
    {
        var endpoint = await EndpointAsync();
        var technician = WebFixtureBase.Technician();
        Assert.True((await Restarts.PlanAsync(technician, endpoint.Id, Now.AddHours(1))).Success);
        var id = (await ShownAsync(endpoint))!.Id;

        await SetAsync(id, EndpointRestartState.Started);
        Assert.False((await Restarts.CancelAsync(technician, id)).Success);
        await SetAsync(id, EndpointRestartState.Failed);
        Assert.Equal(EndpointRestartState.Failed, (await ShownAsync(endpoint))!.State);

        Assert.True((await Restarts.PlanAsync(technician, endpoint.Id, Now.AddHours(2))).Success);
        var shown = await ShownAsync(endpoint);
        Assert.NotEqual(id, shown!.Id);
        Assert.Equal(EndpointRestartState.Planned, shown.State);
    }

    private async Task SetAsync(Guid id, EndpointRestartState state)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.EndpointRestarts.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.State, state));
    }

    private async Task<PlannedRestartView?> ShownAsync(Endpoint endpoint)
    {
        var page = await _fixture.Services.GetRequiredService<EndpointService>().ListAsync(WebFixtureBase.Technician(),
            new EndpointListQuery(endpoint.ClientId, null, null, null, EndpointStatusFilter.All, null));
        return Assert.Single(page.Rows, r => r.Id == endpoint.Id).PlannedRestart;
    }
}
