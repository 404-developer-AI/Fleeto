using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Handlers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using JobType = Fleeto.Core.Entities.JobType;

namespace Fleeto.Signer.Tests;

/// <summary>
/// Deployment tokens (0.9.0): an endpoint that enrolls with one waits for approval, agent-only, bound to its token; only so many may wait
/// per token at once; a token without expiry keeps working and one with an expiry stops; and a waiting endpoint can never be managed, so
/// the signer signs nothing that runs code for it.
/// </summary>
[Collection(SignerCollection.Name)]
public sealed class DeploymentEnrollmentTests
{
    private readonly SignerFixture _fixture;

    public DeploymentEnrollmentTests(SignerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<SigningRequest> EnrollAsync(Site site, string token, string hostname)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return await _fixture.ProcessAsync(SigningRequestKind.AgentEnrollment, site.ClientId, null,
            SignerFixture.EnrollPayload(token, SignerFixture.Csr(key), hostname), "gateway:203.0.113.20");
    }

    [Fact]
    public async Task An_endpoint_from_a_deployment_token_waits_for_approval_as_agent_only()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var (token, row) = await _fixture.Database.CreateDeploymentTokenAsync(site);

        var request = await EnrollAsync(site, token, "WS-INTUNE-1");

        Assert.Equal(SigningRequestState.Completed, request.State);
        var endpointId = Guid.Parse(EnrollResponse.Parser.ParseFrom(request.Result).EndpointId);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var endpoint = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpointId);
        Assert.Equal(EndpointApprovalState.Pending, endpoint.ApprovalState);
        Assert.Equal(row.Id, endpoint.EnrolledWithTokenId);
        Assert.Equal(EndpointTier.AgentOnly, endpoint.Tier);
        Assert.Null(endpoint.ApprovedAt);

        var config = AgentConfig.Parser.ParseFrom((await db.EndpointConfigs.AsNoTracking().SingleAsync(c => c.EndpointId == endpointId)).Payload);
        Assert.Equal(Tier.AgentOnly, config.Tier);
        Assert.Empty(config.Checks);

        var audit = await db.AuditEntries.AsNoTracking().Where(a => a.TargetId == endpointId.ToString()).ToListAsync();
        Assert.Single(audit, a => a.Action == AuditActions.EndpointEnrolledPendingApproval);
        Assert.DoesNotContain(audit, a => a.Action == AuditActions.EndpointEnrolled);
        Assert.All(audit, a => Assert.DoesNotContain(token, a.DetailsJson ?? string.Empty, StringComparison.Ordinal));

        // Unlimited uses: the token is not used up, and a standard token still gives an approved endpoint.
        Assert.Equal(1, await db.EnrollmentTokens.Where(t => t.Id == row.Id).Select(t => t.UseCount).SingleAsync());
        var (standard, _) = await _fixture.Database.CreateEnrollmentTokenAsync(site);
        var approved = await EnrollAsync(site, standard, "WS-STANDARD");
        var approvedId = Guid.Parse(EnrollResponse.Parser.ParseFrom(approved.Result).EndpointId);
        var standardEndpoint = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == approvedId);
        Assert.Equal(EndpointApprovalState.Approved, standardEndpoint.ApprovalState);
        Assert.Null(standardEndpoint.EnrolledWithTokenId);
    }

    [Fact]
    public async Task A_deployment_token_of_the_first_format_works_until_it_expires()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var (token, row) = await _fixture.Database.CreateDeploymentTokenAsync(site, lifetime: TimeSpan.FromDays(30), firstFormat: true);
        Assert.Equal(SigningRequestState.Completed, (await EnrollAsync(site, token, "WS-PACKAGE")).State);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.EnrollmentTokens.Where(t => t.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, _fixture.Now.AddMinutes(-1)));
        Assert.Equal(AgentEnrollmentHandler.ExpiredTokenReason, (await EnrollAsync(site, token, "WS-LATE")).RefusalReason);
    }

    [Fact]
    public async Task Only_so_many_endpoints_of_a_token_wait_at_once()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var (token, row) = await _fixture.Database.CreateDeploymentTokenAsync(site, maxPending: 2);

        Assert.Equal(SigningRequestState.Completed, (await EnrollAsync(site, token, "WS-WAIT-1")).State);
        Assert.Equal(SigningRequestState.Completed, (await EnrollAsync(site, token, "WS-WAIT-2")).State);
        var refused = await EnrollAsync(site, token, "WS-WAIT-3");
        Assert.Equal(SigningRequestState.Refused, refused.State);
        Assert.Equal(EndpointApprovalRules.TooManyPendingReason, refused.RefusalReason);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.False(await db.Endpoints.AnyAsync(e => e.Hostname == "WS-WAIT-3"));
        Assert.Equal(2, await db.EnrollmentTokens.Where(t => t.Id == row.Id).Select(t => t.UseCount).SingleAsync());

        // Once one is approved, there is room again.
        await db.Endpoints.Where(e => e.Hostname == "WS-WAIT-1" && e.ClientId == client.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.ApprovalState, EndpointApprovalState.Approved));
        Assert.Equal(SigningRequestState.Completed, (await EnrollAsync(site, token, "WS-WAIT-4")).State);
    }

    [Fact]
    public async Task A_deployment_token_without_expiry_keeps_working_and_one_with_an_expiry_stops()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var (forever, foreverRow) = await _fixture.Database.CreateDeploymentTokenAsync(site);
        var (yearly, yearlyRow) = await _fixture.Database.CreateDeploymentTokenAsync(site, lifetime: EndpointApprovalRules.DeploymentLifetime);
        Assert.Null(foreverRow.ExpiresAt);
        Assert.True(foreverRow.IsUsable(_fixture.Now.AddYears(20)));
        Assert.False(yearlyRow.IsUsable(_fixture.Now.AddDays(366)));

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.EnrollmentTokens.Where(t => t.Id == yearlyRow.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, _fixture.Now.AddMinutes(-1)));
        }

        Assert.Equal(SigningRequestState.Completed, (await EnrollAsync(site, forever, "WS-FOREVER")).State);
        var expired = await EnrollAsync(site, yearly, "WS-YEARLY");
        Assert.Equal(SigningRequestState.Refused, expired.State);
        Assert.Equal(AgentEnrollmentHandler.ExpiredTokenReason, expired.RefusalReason);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.EnrollmentTokens.Where(t => t.Id == foreverRow.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, _fixture.Now));
        }

        var revoked = await EnrollAsync(site, forever, "WS-REVOKED");
        Assert.Equal(AgentEnrollmentHandler.RevokedTokenReason, revoked.RefusalReason);
    }

    [Fact]
    public async Task A_waiting_endpoint_can_never_be_managed_and_gets_no_job()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.AgentOnly, "WS-PENDING-JOB");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.ApprovalState, EndpointApprovalState.Pending)
            .SetProperty(e => e.AgentVersion, "0.9.0-alpha.15")
            .SetProperty(e => e.WatchdogVersion, "0.9.0-alpha.15"));

        // The check constraint: whoever asks, a waiting endpoint stays agent-only.
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Tier, EndpointTier.Managed)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);

        var technician = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, displayName: "Tess Tech");
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = Guid.NewGuid(), Type = JobType.RecoverAgent,
            ScriptName = AgentRecoveryRules.JobName(JobType.RecoverAgent), TimeoutSeconds = AgentRecoveryRules.TimeoutSeconds,
            MaxOutputBytes = AgentRecoveryRules.MaxOutputBytes, CreatedAt = _fixture.Now, ValidUntil = _fixture.Now + AgentRecoveryRules.Validity,
            InitiatedByUserId = technician.Id, InitiatedByName = "Tess Tech"
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        await _fixture.ProcessAsync(SigningRequestKind.Job, job.ClientId, job.Id, [], "web:198.51.100.40");

        var after = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(JobState.Refused, after.State);
        Assert.Equal(JobHandler.NotManagedReason, after.RefusalReason);
        Assert.Null(after.Signature);
    }
}
