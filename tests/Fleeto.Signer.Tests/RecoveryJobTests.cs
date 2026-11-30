using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Handlers;
using Microsoft.EntityFrameworkCore;
using JobType = Fleeto.Core.Entities.JobType;

namespace Fleeto.Signer.Tests;

/// <summary>
/// Recover agent (0.9.0): the signer signs a recovery of the agent or the watchdog with nothing in it but the type, only for a user who
/// may recover agents, on a managed endpoint whose service that runs it is new enough, valid for at most 10 minutes and at most 3 times a
/// minute per endpoint.
/// </summary>
[Collection(SignerCollection.Name)]
public sealed class RecoveryJobTests
{
    private readonly SignerFixture _fixture;

    public RecoveryJobTests(SignerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(Endpoint Endpoint, Guid TechnicianId)> EndpointAsync(EndpointTier tier = EndpointTier.Managed, string version = "0.9.0-alpha.14")
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, tier, "WS-RECOVER", EndpointClass.Workstation);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.AgentVersion, version).SetProperty(e => e.WatchdogVersion, version));
        }

        var technician = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, displayName: "Tess Tech");
        return (endpoint, technician.Id);
    }

    private async Task<Job> RequestAsync(Endpoint endpoint, Guid initiator, JobType type, TimeSpan? validity = null)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = Guid.NewGuid(), Type = type,
            ScriptName = AgentRecoveryRules.JobName(type), TimeoutSeconds = AgentRecoveryRules.TimeoutSeconds, MaxOutputBytes = AgentRecoveryRules.MaxOutputBytes,
            CreatedAt = _fixture.Now, ValidUntil = _fixture.Now + (validity ?? AgentRecoveryRules.Validity), InitiatedByUserId = initiator,
            InitiatedByName = "Tess Tech"
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        await _fixture.ProcessAsync(SigningRequestKind.Job, job.ClientId, job.Id, [], "web:198.51.100.40");
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
    }

    [Fact]
    public async Task A_recovery_is_signed_with_nothing_in_it_but_its_type()
    {
        var (endpoint, technician) = await EndpointAsync();

        var agent = await RequestAsync(endpoint, technician, JobType.RecoverAgent);
        var watchdog = await RequestAsync(endpoint, technician, JobType.RecoverWatchdog);

        foreach (var (job, type) in new[] { (agent, Protocol.Agent.V1.JobType.RecoverAgent), (watchdog, Protocol.Agent.V1.JobType.RecoverWatchdog) })
        {
            Assert.Equal(JobState.Queued, job.State);
            Assert.True(Ed25519.Verify(_fixture.KeyRing.SigningPublicKey, SignatureContexts.Job, job.Payload, job.Signature!));
            var payload = JobPayload.Parser.ParseFrom(job.Payload);
            Assert.Equal(type, payload.Type);
            Assert.NotNull(payload.Recover);
            Assert.Null(payload.Script);
            Assert.Null(payload.Restart);
            Assert.Null(payload.PatchInstall);
            Assert.Equal(endpoint.Id.ToString("D"), payload.EndpointId);
        }
    }

    [Fact]
    public async Task A_recovery_breaking_a_rule_is_refused()
    {
        var (endpoint, technician) = await EndpointAsync();
        var readOnly = await _fixture.Database.CreateUserAsync(FleetoRoles.ReadOnly);
        var (agentOnly, _) = await EndpointAsync(EndpointTier.AgentOnly);
        var (old, _) = await EndpointAsync(version: "0.9.0-alpha.13");

        Assert.Equal(JobState.Refused, (await RequestAsync(endpoint, readOnly.Id, JobType.RecoverAgent)).State);
        Assert.Equal(JobState.Refused, (await RequestAsync(agentOnly, technician, JobType.RecoverAgent)).State);
        Assert.Equal(JobState.Refused, (await RequestAsync(old, technician, JobType.RecoverWatchdog)).State);
        var tooLong = await RequestAsync(endpoint, technician, JobType.RecoverAgent, TimeSpan.FromHours(1));
        Assert.Equal(JobType.RecoverAgent, tooLong.Type);
        Assert.Equal(JobState.Refused, tooLong.State);
        Assert.Equal(JobHandler.RecoverValidityReason, tooLong.RefusalReason);
    }

    [Fact]
    public async Task An_endpoint_is_recovered_at_most_three_times_a_minute()
    {
        var (endpoint, technician) = await EndpointAsync();
        for (var i = 0; i < AgentRecoveryRules.MaxPerWindow; i++)
        {
            Assert.Equal(JobState.Queued, (await RequestAsync(endpoint, technician, i % 2 == 0 ? JobType.RecoverAgent : JobType.RecoverWatchdog)).State);
        }

        var fourth = await RequestAsync(endpoint, technician, JobType.RecoverAgent);
        Assert.Equal(JobState.Refused, fourth.State);
        Assert.Equal(JobHandler.RecoverRateReason, fourth.RefusalReason);
    }
}
