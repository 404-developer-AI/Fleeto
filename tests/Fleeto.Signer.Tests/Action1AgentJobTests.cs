using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Security;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Handlers;
using Microsoft.EntityFrameworkCore;
using JobType = Fleeto.Core.Entities.JobType;
using ScriptLanguage = Fleeto.Core.Entities.ScriptLanguage;

namespace Fleeto.Signer.Tests;

/// <summary>
/// Guarantees the one job whose script nobody writes (0.4.0 step 3): installing the Action1 agent. The signer composes
/// the body itself from the installer link of the client's organization, so web can name the endpoint but never what
/// runs on it. Without a link, with a link that is not an Action1 download, on Linux or on an endpoint that is not
/// managed, nothing is signed.
/// </summary>
[Collection(SignerCollection.Name)]
public sealed class Action1AgentJobTests
{
    private const string InstallerUrl = "https://app.eu.action1.com/agent/9f2c/Windows/agent(Contoso).msi";

    private readonly SignerFixture _fixture;

    public Action1AgentJobTests(SignerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(Client Client, Endpoint Endpoint, Guid TechnicianId)> ScopeAsync(string? installerUrl = InstallerUrl,
        EndpointTier tier = EndpointTier.Managed, string osPlatform = "windows", bool confirmed = true)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, tier, "WS-A1");
        var technician = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician, displayName: "Tess Tech");

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        if (osPlatform != "windows")
        {
            var row = await db.Endpoints.SingleAsync(e => e.Id == endpoint.Id);
            row.OsPlatform = osPlatform;
        }

        var integration = await db.Integrations.FirstOrDefaultAsync(i => i.Type == IntegrationType.Action1);
        if (integration is null)
        {
            integration = new Integration
            {
                Id = Guid.NewGuid(), Type = IntegrationType.Action1, Region = Action1Region.Europe, EncryptedCredentials = "x",
                CredentialName = "api-key@action1.com", CreatedAt = _fixture.Now, UpdatedAt = _fixture.Now
            };
            db.Integrations.Add(integration);
        }

        db.IntegrationMappings.Add(new IntegrationMapping
        {
            Id = Guid.NewGuid(),
            IntegrationId = integration.Id,
            ClientId = client.Id,
            ExternalTenantId = "org-" + client.Code,
            ExternalTenantName = client.Code,
            AgentInstallerUrl = installerUrl ?? string.Empty, AgentInstallerConfirmedSha256 = confirmed ? Action1AgentInstall.ConfirmationHash(client.Id, "org-" + client.Code, installerUrl ?? string.Empty) : null,
            CreatedAt = _fixture.Now
        });
        await db.SaveChangesAsync();
        return (client, endpoint, technician.Id);
    }

    private async Task<Job> CreateJobAsync(Client client, Endpoint endpoint, Guid technicianId, string? installerUrl = InstallerUrl)
    {
        // Web binds the job to the body the link gives at that moment, exactly as PatchService does.
        var scriptSha256 = Action1AgentInstall.IsValidInstallerUrl(installerUrl)
            ? ScriptLanguages.Sha256(Action1AgentInstall.Body(installerUrl!))
            : string.Empty;
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var job = new Job
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            EndpointId = endpoint.Id,
            BatchId = Guid.NewGuid(),
            Type = JobType.Action1Agent,
            ScriptName = Action1AgentInstall.JobName,
            Language = ScriptLanguage.PowerShell,
            ScriptSha256 = scriptSha256,
            TimeoutSeconds = Action1AgentInstall.TimeoutSeconds,
            MaxOutputBytes = Action1AgentInstall.MaxOutputBytes,
            CreatedAt = _fixture.Now,
            ValidUntil = _fixture.Now.AddHours(24),
            InitiatedByUserId = technicianId,
            InitiatedByName = "Tess Tech",
            State = JobState.PendingSignature
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    /// <summary>The job that removes the Action1 agent (0.6.0), bound to the body as PatchService binds it.</summary>
    private async Task<Job> CreateRemovalJobAsync(Client client, Endpoint endpoint, Guid technicianId, string? sha256 = null)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var job = new Job
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            EndpointId = endpoint.Id,
            BatchId = Guid.NewGuid(),
            Type = JobType.Action1AgentRemoval,
            ScriptName = Action1AgentRemoval.JobName,
            Language = ScriptLanguage.PowerShell,
            ScriptSha256 = sha256 ?? ScriptLanguages.Sha256(Action1AgentRemoval.Body()),
            TimeoutSeconds = Action1AgentRemoval.TimeoutSeconds,
            MaxOutputBytes = Action1AgentRemoval.MaxOutputBytes,
            CreatedAt = _fixture.Now,
            ValidUntil = _fixture.Now.AddHours(24),
            InitiatedByUserId = technicianId,
            InitiatedByName = "Tess Tech",
            State = JobState.PendingSignature
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    [Fact]
    public async Task The_signer_writes_the_removal_job_itself_and_it_uninstalls_without_a_restart()
    {
        var (client, endpoint, technicianId) = await ScopeAsync();
        var job = await CreateRemovalJobAsync(client, endpoint, technicianId);

        var (request, signed) = await SignAsync(job);

        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.Equal(JobState.Queued, signed.State);
        var payload = JobPayload.Parser.ParseFrom(signed.Payload);
        Assert.Equal(Action1AgentRemoval.JobName, payload.Script.Name);
        Assert.Equal(Action1AgentRemoval.Body(), payload.Script.Body);
        Assert.Contains("'/x'", payload.Script.Body);
        Assert.Contains("/norestart", payload.Script.Body);
        Assert.Equal(Protocol.Agent.V1.JobRunAs.Service, payload.RunAs);
        Assert.Equal(payload.Script.Sha256, signed.ScriptSha256);
    }

    [Fact]
    public async Task A_removal_job_with_another_body_or_on_Linux_is_refused()
    {
        var (client, endpoint, technicianId) = await ScopeAsync();
        var (_, changed) = await SignAsync(await CreateRemovalJobAsync(client, endpoint, technicianId, ScriptLanguages.Sha256("Remove-Item C:\\")));
        Assert.Equal((JobState.Refused, JobHandler.AgentRemovalChangedReason), (changed.State, changed.RefusalReason));

        var (linuxClient, linux, linuxTechnicianId) = await ScopeAsync(osPlatform: "linux");
        var (_, refused) = await SignAsync(await CreateRemovalJobAsync(linuxClient, linux, linuxTechnicianId));
        Assert.Equal((JobState.Refused, JobHandler.AgentRemovalPlatformReason), (refused.State, refused.RefusalReason));
        Assert.Null(refused.Payload);
    }

    private async Task<(SigningRequest Request, Job Job)> SignAsync(Job job)
    {
        var request = await _fixture.ProcessAsync(SigningRequestKind.Job, job.ClientId, job.Id, [], "web:198.51.100.40");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return (request, await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == job.Id));
    }

    [Fact]
    public async Task The_signer_writes_the_installer_job_itself_from_the_link_of_the_client()
    {
        var (client, endpoint, technicianId) = await ScopeAsync();
        var job = await CreateJobAsync(client, endpoint, technicianId);

        var (request, signed) = await SignAsync(job);

        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.Equal(JobState.Queued, signed.State);
        Assert.True(Ed25519.Verify(_fixture.KeyRing.SigningPublicKey, SignatureContexts.Job, signed.Payload, signed.Signature!));

        var payload = JobPayload.Parser.ParseFrom(signed.Payload);
        Assert.Equal(endpoint.Id.ToString("D"), payload.EndpointId);
        Assert.Equal(Protocol.Agent.V1.ScriptLanguage.Powershell, payload.Script.Language);
        Assert.Equal(Action1AgentInstall.JobName, payload.Script.Name);
        Assert.Contains(InstallerUrl, payload.Script.Body);
        Assert.Contains("msiexec.exe", payload.Script.Body);
        // Nothing restarts: a patch deployment decides that, not the installation of the agent.
        Assert.Contains("/norestart", payload.Script.Body);
        Assert.Equal(Protocol.Agent.V1.JobRunAs.Service, payload.RunAs);
        Assert.Equal((uint)Action1AgentInstall.TimeoutSeconds, payload.TimeoutSeconds);
        // What web asked for and what the signer wrote are the same body: the hash binds the two.
        Assert.Equal(payload.Script.Sha256, signed.ScriptSha256);
        Assert.Equal(ScriptLanguages.Sha256(payload.Script.Body), payload.Script.Sha256);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var audit = await db.AuditEntries.AsNoTracking()
            .SingleAsync(a => a.Action == AuditActions.JobSigned && a.TargetId == job.Id.ToString());
        // The link names the customer's organization, so only its host is written down.
        Assert.Contains("app.eu.action1.com", audit.DetailsJson);
        Assert.DoesNotContain("/agent/9f2c/", audit.DetailsJson);
    }

    [Fact]
    public async Task Without_an_installer_link_for_the_client_nothing_is_signed()
    {
        var (client, endpoint, technicianId) = await ScopeAsync(installerUrl: null);
        var job = await CreateJobAsync(client, endpoint, technicianId);

        var (_, refused) = await SignAsync(job);

        Assert.Equal(JobState.Refused, refused.State);
        Assert.Equal(JobHandler.AgentInstallerReason, refused.RefusalReason);
        Assert.Null(refused.Payload);
    }

    [Fact]
    public async Task A_link_that_is_not_an_Action1_download_is_refused_by_the_signer()
    {
        // An admin can paste anything in Settings; the signer is the one that decides what ends up in a job.
        var (client, endpoint, technicianId) = await ScopeAsync(installerUrl: "https://example.test/evil.msi");
        var job = await CreateJobAsync(client, endpoint, technicianId);

        var (_, refused) = await SignAsync(job);

        Assert.Equal(JobState.Refused, refused.State);
        Assert.Equal(JobHandler.AgentInstallerReason, refused.RefusalReason);
    }

    [Fact]
    public async Task A_link_that_changed_after_the_technician_asked_is_refused()
    {
        var (client, endpoint, technicianId) = await ScopeAsync();
        var job = await CreateJobAsync(client, endpoint, technicianId);

        // An admin changes the organization's installer link between the request and the signature: what would run is no
        // longer what the technician chose.
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var mapping = await db.IntegrationMappings.SingleAsync(m => m.ClientId == client.Id);
            mapping.AgentInstallerUrl = "https://app.eu.action1.com/agent/other/Windows/agent.msi";
            await db.SaveChangesAsync();
        }

        var (_, refused) = await SignAsync(job);

        Assert.Equal(JobState.Refused, refused.State);
        Assert.Equal(JobHandler.AgentInstallerChangedReason, refused.RefusalReason);
        Assert.Null(refused.Payload);
    }

    [Fact]
    public async Task A_Linux_endpoint_is_refused_until_Linux_patch_management_exists()
    {
        var (client, endpoint, technicianId) = await ScopeAsync(osPlatform: "linux");
        var job = await CreateJobAsync(client, endpoint, technicianId);

        var (_, refused) = await SignAsync(job);

        Assert.Equal(JobState.Refused, refused.State);
        Assert.Equal(JobHandler.AgentPlatformReason, refused.RefusalReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_link_no_admin_confirmed_for_this_client_and_organization_is_never_signed(bool automatic)
    {
        var (client, endpoint, technicianId) = await ScopeAsync(confirmed: false);
        await LinkPatchPolicyAsync(client, autoInstall: true);
        var initiator = automatic ? Action1AgentInstall.AutomaticInitiator : technicianId;

        var (_, refused) = await SignAsync(await CreateJobAsync(client, endpoint, initiator));
        Assert.Equal((JobState.Refused, Action1AgentInstall.NotConfirmedReason), (refused.State, refused.RefusalReason));
        Assert.Null(refused.Payload);

        // A confirmation of the same link for another client or another organization does not count.
        foreach (var other in new[]
                 {
                     Action1AgentInstall.ConfirmationHash(Guid.NewGuid(), "org-" + client.Code, InstallerUrl),
                     Action1AgentInstall.ConfirmationHash(client.Id, "org-other", InstallerUrl)
                 })
        {
            await using (var db = _fixture.Database.DbFactory.CreateSystem())
            {
                await db.IntegrationMappings.Where(m => m.ClientId == client.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.AgentInstallerConfirmedSha256, other));
            }

            var (_, again) = await SignAsync(await CreateJobAsync(client, endpoint, initiator));
            Assert.Equal(JobState.Refused, again.State);
        }
    }

    /// <summary>Links a patch policy to the client (0.6.0), with or without the automatic installation of the agent.</summary>
    private async Task LinkPatchPolicyAsync(Client client, bool autoInstall)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var policy = new PatchPolicy
        {
            Id = Guid.NewGuid(), ClientId = client.Id, Name = "Weekly " + client.Code, AutoInstallAgent = autoInstall,
            CreatedAt = _fixture.Now, UpdatedAt = _fixture.Now
        };
        db.PatchPolicies.Add(policy);
        db.ClientPatchPolicies.Add(new ClientPatchPolicy { ClientId = client.Id, PatchPolicyId = policy.Id, CreatedAt = _fixture.Now });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_automatic_installation_is_signed_while_the_patch_policy_of_the_endpoint_asks_for_it()
    {
        // 0.6.0: Fleeto starts the installation itself; no user is behind it, the patch policy is.
        var (client, endpoint, _) = await ScopeAsync();
        await LinkPatchPolicyAsync(client, autoInstall: true);
        var job = await CreateJobAsync(client, endpoint, Action1AgentInstall.AutomaticInitiator);

        var (request, signed) = await SignAsync(job);

        Assert.Equal(SigningRequestState.Completed, request.State);
        Assert.Equal(JobState.Queued, signed.State);
        Assert.Contains(InstallerUrl, JobPayload.Parser.ParseFrom(signed.Payload).Script.Body);
    }

    [Fact]
    public async Task An_automatic_installation_is_refused_when_the_patch_policy_does_not_ask_for_it()
    {
        var (withoutPolicy, endpoint, _) = await ScopeAsync();
        var (_, none) = await SignAsync(await CreateJobAsync(withoutPolicy, endpoint, Action1AgentInstall.AutomaticInitiator));
        Assert.Equal((JobState.Refused, JobHandler.AutomaticPolicyReason), (none.State, none.RefusalReason));

        var (switchedOff, other, _) = await ScopeAsync();
        await LinkPatchPolicyAsync(switchedOff, autoInstall: false);
        var (_, off) = await SignAsync(await CreateJobAsync(switchedOff, other, Action1AgentInstall.AutomaticInitiator));
        Assert.Equal((JobState.Refused, JobHandler.AutomaticPolicyReason), (off.State, off.RefusalReason));
        Assert.Null(off.Payload);
    }

    [Fact]
    public async Task An_automatic_installation_is_refused_after_the_agent_was_removed_through_Fleeto()
    {
        var (client, endpoint, _) = await ScopeAsync();
        await LinkPatchPolicyAsync(client, autoInstall: true);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.Action1AgentInstallStates.Add(new Action1AgentInstallState
            {
                EndpointId = endpoint.Id, ClientId = client.Id, Status = Action1AgentStatus.Removed, UpdatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        var (_, refused) = await SignAsync(await CreateJobAsync(client, endpoint, Action1AgentInstall.AutomaticInitiator));

        Assert.Equal((JobState.Refused, JobHandler.AutomaticRemovedReason), (refused.State, refused.RefusalReason));
    }

    [Fact]
    public async Task No_other_job_is_signed_without_a_user()
    {
        // The automatic initiator is no user: it never lets a removal or a script through, whatever the patch policy says.
        var (client, endpoint, _) = await ScopeAsync();
        await LinkPatchPolicyAsync(client, autoInstall: true);

        var (_, refused) = await SignAsync(await CreateRemovalJobAsync(client, endpoint, Action1AgentInstall.AutomaticInitiator));

        Assert.Equal((JobState.Refused, JobHandler.AutomaticTypeReason), (refused.State, refused.RefusalReason));
        Assert.Null(refused.Payload);
    }

    [Fact]
    public async Task An_agent_only_endpoint_is_refused_like_every_other_job()
    {
        var (client, endpoint, technicianId) = await ScopeAsync(tier: EndpointTier.AgentOnly);
        var job = await CreateJobAsync(client, endpoint, technicianId);

        var (_, refused) = await SignAsync(job);

        Assert.Equal(JobState.Refused, refused.State);
        Assert.Equal(JobHandler.NotManagedReason, refused.RefusalReason);
    }

    [Fact]
    public async Task While_the_instance_patches_with_Fleeto_an_installation_is_refused_and_a_removal_is_still_signed()
    {
        var (client, endpoint, technicianId) = await ScopeAsync();
        var install = await CreateJobAsync(client, endpoint, technicianId);
        var removal = await CreateRemovalJobAsync(client, endpoint, technicianId);
        await _fixture.Database.SetPatchManagerAsync(PatchManager.Fleeto);
        try
        {
            var (_, refused) = await SignAsync(install);
            Assert.Equal((JobState.Refused, PatchManagement.InstallRefusal), (refused.State, refused.RefusalReason));
            Assert.Null(refused.Payload);

            var (_, signed) = await SignAsync(removal);
            Assert.Equal(JobState.Queued, signed.State);
        }
        finally
        {
            await _fixture.Database.SetPatchManagerAsync(PatchManager.Action1);
        }
    }
}
