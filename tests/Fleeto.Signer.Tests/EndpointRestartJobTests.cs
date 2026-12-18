using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Handlers;
using Microsoft.EntityFrameworkCore;
using JobType = Fleeto.Core.Entities.JobType;

namespace Fleeto.Signer.Tests;

/// <summary>
/// Restart now and Restart later (0.9.0): the signer signs a restart of a user who may restart endpoints, at once and valid for at most 10
/// minutes; and the job of a planned restart only while the plan names it and is due, checked as the user who planned it.
/// </summary>
[Collection(SignerCollection.Name)]
public sealed class EndpointRestartJobTests
{
    private readonly SignerFixture _fixture;

    public EndpointRestartJobTests(SignerFixture fixture) => _fixture = fixture;

    private async Task<Endpoint> EndpointAsync(EndpointTier tier = EndpointTier.Managed)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, tier, "SRV-RESTART");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.AgentVersion, RestartRules.ImmediateAgentVersion));
        return endpoint;
    }

    private async Task<Job> SignAsync(Endpoint endpoint, Guid initiator, DateTime validUntil, EndpointRestart? planned = null)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = Guid.NewGuid(), Type = JobType.Restart,
            ScriptName = RestartRules.JobName, TimeoutSeconds = 1800, MaxOutputBytes = RestartRules.MaxOutputBytes, CreatedAt = _fixture.Now,
            ValidUntil = validUntil, InitiatedByUserId = initiator, InitiatedByName = "Tess Tech"
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        if (planned is not null)
        {
            planned.JobId = job.Id;
            db.EndpointRestarts.Add(planned);
            await db.SaveChangesAsync();
        }

        await _fixture.ProcessAsync(SigningRequestKind.Job, job.ClientId, job.Id, [], planned is null ? "web:198.51.100.40" : "workers:planned-restarts");
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
    }

    private EndpointRestart Plan(Endpoint endpoint, Guid user, TimeSpan dueAgo, EndpointRestartState state = EndpointRestartState.Started) => new()
    {
        Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, DueAt = _fixture.Now - dueAgo, RequestedByUserId = user,
        RequestedByName = "Tess Tech", RequestedAt = _fixture.Now.AddDays(-1), State = state,
        ClosedAt = state == EndpointRestartState.Cancelled ? _fixture.Now : null
    };

    private Task<Job> SignPlannedAsync(Endpoint endpoint, EndpointRestart planned) =>
        SignAsync(endpoint, AutomationTasks.AutomaticInitiator, planned.DueAt + RestartRules.PlannedWindow, planned);

    [Fact]
    public async Task Restart_now_is_signed_as_an_immediate_restart_for_a_user_who_may_restart()
    {
        var endpoint = await EndpointAsync();
        var technician = (await _fixture.Database.CreateUserAsync(FleetoRoles.Technician)).Id;
        var readOnly = (await _fixture.Database.CreateUserAsync(FleetoRoles.ReadOnly)).Id;
        var valid = _fixture.Now + RestartRules.NowValidity;

        var job = await SignAsync(endpoint, technician, valid);
        Assert.Equal(JobState.Queued, job.State);
        var payload = JobPayload.Parser.ParseFrom(job.Payload);
        Assert.Equal(Protocol.Agent.V1.JobType.Restart, payload.Type);
        Assert.True(payload.Restart.Immediate);
        Assert.Null(payload.Script);

        Assert.Equal((JobState.Refused, JobHandler.InitiatorReason), Outcome(await SignAsync(endpoint, readOnly, valid)));
        Assert.Equal((JobState.Refused, JobHandler.RestartValidityReason), Outcome(await SignAsync(endpoint, technician, _fixture.Now.AddHours(1))));
        Assert.Equal((JobState.Refused, JobHandler.NotManagedReason), Outcome(await SignAsync(await EndpointAsync(EndpointTier.AgentOnly), technician, valid)));
    }

    [Fact]
    public async Task A_planned_restart_is_signed_with_its_minute_of_notice_only_while_it_is_due_and_its_user_may()
    {
        var technician = (await _fixture.Database.CreateUserAsync(FleetoRoles.Technician)).Id;
        var readOnly = (await _fixture.Database.CreateUserAsync(FleetoRoles.ReadOnly)).Id;
        // A technician without a group reaches nothing.
        var outside = (await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, allClients: false)).Id;
        var minute = TimeSpan.FromMinutes(1);

        var endpoint = await EndpointAsync();
        var job = await SignPlannedAsync(endpoint, Plan(endpoint, technician, minute));
        Assert.Equal(JobState.Queued, job.State);
        Assert.False(JobPayload.Parser.ParseFrom(job.Payload).Restart.Immediate);

        foreach (var (user, dueAgo, state, reason) in new[]
                 {
                     (technician, -TimeSpan.FromMinutes(5), EndpointRestartState.Started, JobHandler.PlannedRestartReason),
                     (technician, minute, EndpointRestartState.Cancelled, JobHandler.PlannedRestartReason),
                     (readOnly, minute, EndpointRestartState.Started, JobHandler.InitiatorReason),
                     (outside, minute, EndpointRestartState.Started, JobHandler.AccessReason)
                 })
        {
            var other = await EndpointAsync();
            Assert.Equal((JobState.Refused, reason), Outcome(await SignPlannedAsync(other, Plan(other, user, dueAgo, state))));
        }

        // Without a plan that names it, a restart without a user is nothing.
        Assert.Equal((JobState.Refused, JobHandler.PlannedRestartReason),
            Outcome(await SignAsync(endpoint, AutomationTasks.AutomaticInitiator, _fixture.Now.AddMinutes(5))));
    }

    private static (JobState, string?) Outcome(Job job) => (job.State, job.RefusalReason);
}
