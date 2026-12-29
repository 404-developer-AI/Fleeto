using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// What Fleeto shows about patch management (0.4.0 step 2): an agent-only endpoint gets nothing, a client without an
/// Action1 mapping says so instead of showing zero, missing updates come most severe first, compliance counts only
/// endpoints the product covers, and a client-restricted caller sees nothing of another client. Deployments (step 3):
/// only a technician or admin starts one, an endpoint that cannot take part is skipped with the reason, a run per client,
/// and chosen updates are checked against what the endpoint is really missing.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class PatchServiceTests
{
    private readonly WebFixture _fixture;

    public PatchServiceTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private PatchService Patches => _fixture.Services.GetRequiredService<PatchService>();

    private async Task<(Client Client, Endpoint Endpoint)> SeedAsync(string code, EndpointTier tier = EndpointTier.Managed,
        bool mapped = true)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync(code);
        var site = await _fixture.Database.CreateSiteAsync(client.Id, "Site " + Guid.NewGuid().ToString("N")[..6]);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, tier, "PATCH-" + code);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        if (mapped)
        {
            var integration = await db.Integrations.FirstOrDefaultAsync(i => i.Type == IntegrationType.Action1);
            if (integration is null)
            {
                integration = new Integration
                {
                    Id = Guid.NewGuid(),
                    Type = IntegrationType.Action1,
                    Region = Action1Region.Europe,
                    EncryptedCredentials = "x",
                    CredentialName = "api-key@action1.com",
                    CreatedAt = _fixture.Database.Time.GetUtcNow().UtcDateTime,
                    UpdatedAt = _fixture.Database.Time.GetUtcNow().UtcDateTime
                };
                db.Integrations.Add(integration);
            }

            // Another test of the collection may have switched it off, and then no state of Action1 is current.
            integration.Enabled = true;
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(),
                IntegrationId = integration.Id,
                ClientId = client.Id,
                ExternalTenantId = "org-" + code,
                ExternalTenantName = code,
                CreatedAt = _fixture.Database.Time.GetUtcNow().UtcDateTime
            });
        }

        await db.SaveChangesAsync();
        return (client, endpoint);
    }

    private async Task StoreStateAsync(Endpoint endpoint, int critical, int other, PatchCoverage coverage = PatchCoverage.Active,
        params (string Name, PatchSeverity Severity)[] missing)
    {
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        db.EndpointPatchStates.Add(new EndpointPatchState
        {
            EndpointId = endpoint.Id,
            ClientId = endpoint.ClientId,
            ExternalEndpointId = Guid.NewGuid().ToString(),
            ExternalTenantId = "org",
            Coverage = coverage,
            MissingCritical = critical,
            MissingOther = other,
            ProductLastSeenAt = now,
            ProductAgentVersion = "2.0.33",
            UpdatedAt = now
        });
        foreach (var (name, severity) in missing)
        {
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(),
                EndpointId = endpoint.Id,
                ClientId = endpoint.ClientId,
                ExternalUpdateId = name,
                Name = name,
                Vendor = "Vendor",
                Version = "1.0",
                InstalledVersion = "0.9",
                ReleaseDate = new DateOnly(2026, 9, 9),
                UpdateType = "Security Updates",
                ApprovalStatus = "New",
                Cves = ["CVE-2026-1001", "CVE-2026-1002"],
                Severity = severity,
                UpdatedAt = now
            });
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_agent_only_endpoint_has_no_patch_state()
    {
        var (_, endpoint) = await SeedAsync("PA1" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant(), EndpointTier.AgentOnly);

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);

        Assert.NotNull(view);
        Assert.False(view!.Managed);
        Assert.Null(view.State);
    }

    [Fact]
    public async Task A_client_without_an_Action1_mapping_says_so_instead_of_showing_nothing_missing()
    {
        var (_, endpoint) = await SeedAsync("PA2" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant(), mapped: false);

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);

        Assert.True(view!.Managed);
        Assert.False(view.Configured);
        Assert.Null(view.State);
    }

    [Fact]
    public async Task The_missing_updates_of_an_endpoint_come_most_severe_first()
    {
        var (_, endpoint) = await SeedAsync("PA3" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(endpoint, critical: 1, other: 2,
            missing: [("Chrome", PatchSeverity.Important), ("Windows", PatchSeverity.Critical), ("Reader", PatchSeverity.Low)]);

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);

        Assert.NotNull(view!.State);
        Assert.False(view.State!.IsCompliant);
        Assert.Equal(["Windows", "Chrome", "Reader"], view.Missing.Select(m => m.Name));
        Assert.NotNull(view.DetailUpdatedAt);
        var first = view.Missing[0];
        Assert.Equal(("0.9", new DateOnly(2026, 9, 9), "Security Updates", "New"),
            (first.InstalledVersion, first.ReleaseDate, first.UpdateType, first.ApprovalStatus));
        Assert.Equal(["CVE-2026-1001", "CVE-2026-1002"], first.CveList);
    }

    [Fact]
    public async Task Compliance_counts_only_the_endpoints_patch_management_covers()
    {
        var code = "PA4" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        var (client, first) = await SeedAsync(code);
        var site = await _fixture.Database.CreateSiteAsync(client.Id, "Second " + Guid.NewGuid().ToString("N")[..6]);
        var second = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "PATCH-2");
        var third = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "PATCH-3");
        await StoreStateAsync(first, critical: 0, other: 0);
        await StoreStateAsync(second, critical: 2, other: 0);
        // The third endpoint has no state at all: it is not counted, in neither direction.

        var compliance = await Patches.GetComplianceAsync(WebFixture.Technician(), client.Id);

        Assert.Equal(2, compliance.Covered);
        Assert.Equal(1, compliance.Compliant);
        Assert.Equal(1, compliance.MissingCritical);
        Assert.Equal(50, compliance.Percentage);

        var perSite = await Patches.GetComplianceAsync(WebFixture.Technician(), null, site.Id);
        Assert.Equal(1, perSite.Covered);
        Assert.Equal(0, perSite.Compliant);
        Assert.DoesNotContain(third.Id, new[] { first.Id, second.Id });
    }

    [Fact]
    public async Task An_endpoint_whose_state_is_not_current_is_covered_but_never_compliant_and_says_why()
    {
        var code = "PA9" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        var (client, first) = await SeedAsync(code);
        var site = await _fixture.Database.CreateSiteAsync(client.Id, "Second " + Guid.NewGuid().ToString("N")[..6]);
        var second = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "PATCH-UNKNOWN");
        await StoreStateAsync(first, critical: 0, other: 0);
        await StoreStateAsync(second, critical: 0, other: 0);
        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.EndpointPatchStates.Where(s => s.EndpointId == second.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.ScanFailingSince, now).SetProperty(x => x.ScanProblem, "Fleeto could not read from Action1 how many updates this endpoint misses."));

        var compliance = await Patches.GetComplianceAsync(WebFixture.Technician(), client.Id);
        Assert.Equal((2, 1, 1), (compliance.Covered, compliance.Compliant, compliance.NotCurrent));
        Assert.Null((await Patches.GetAsync(WebFixture.Technician(), first.Id))!.NotCurrentReason);
        Assert.Contains("how many updates", (await Patches.GetAsync(WebFixture.Technician(), second.Id))!.NotCurrentReason);

        // Switched off: what is stored stays visible, and none of it says how the endpoints are doing now.
        await db.Integrations.ExecuteUpdateAsync(i => i.SetProperty(x => x.Enabled, false));
        try
        {
            compliance = await Patches.GetComplianceAsync(WebFixture.Technician(), client.Id);
            Assert.Equal((2, 0, 2), (compliance.Covered, compliance.Compliant, compliance.NotCurrent));
            Assert.Contains("switched off", (await Patches.GetAsync(WebFixture.Technician(), first.Id))!.NotCurrentReason);
        }
        finally
        {
            await db.Integrations.ExecuteUpdateAsync(i => i.SetProperty(x => x.Enabled, true));
        }
    }

    [Fact]
    public async Task A_client_restricted_caller_sees_no_patch_state_of_another_client()
    {
        var (mine, _) = await SeedAsync("PA5" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var (_, theirs) = await SeedAsync("PA6" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(theirs, critical: 3, other: 1);
        var caller = WebFixtureBase.CallerWith(new RestrictedClientScope([mine.Id]), FleetoRoles.Technician);

        Assert.Null(await Patches.GetAsync(caller, theirs.Id));
        Assert.Equal(0, (await Patches.GetComplianceAsync(caller)).Covered);
    }

    // Deployments (0.4.0 step 3). Web only writes what was asked for; the workers hand it to the product.

    [Fact]
    public async Task A_read_only_user_cannot_start_a_deployment()
    {
        var (_, endpoint) = await SeedAsync("PD1" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(endpoint, critical: 1, other: 0);
        var caller = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);

        var result = await Patches.StartDeploymentAsync(caller, [endpoint.Id]);

        Assert.False(result.Success);
        Assert.Equal(ServiceResult.ForbiddenProblem, result.Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Empty(await db.PatchDeploymentTargets.AsNoTracking().Where(t => t.EndpointId == endpoint.Id).ToListAsync());
    }

    [Fact]
    public async Task An_endpoint_that_cannot_take_a_deployment_is_skipped_with_the_reason()
    {
        var code = "PD2" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        var (client, agentOnly) = await SeedAsync(code, EndpointTier.AgentOnly);
        var site = await _fixture.Database.CreateSiteAsync(client.Id, "Second " + Guid.NewGuid().ToString("N")[..6]);
        var unknownToProduct = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "NO-STATE");
        var compliant = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "COMPLIANT");
        var missing = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "MISSING");
        await StoreStateAsync(compliant, critical: 0, other: 0);
        await StoreStateAsync(missing, critical: 1, other: 0, missing: [("Windows", PatchSeverity.Critical)]);

        var result = await Patches.StartDeploymentAsync(WebFixture.Technician(),
            [agentOnly.Id, unknownToProduct.Id, compliant.Id, missing.Id]);

        Assert.True(result.Success);
        var run = result.Value!;
        Assert.Equal(missing.Id, Assert.Single(Assert.Single(run.Deployments).Targets).EndpointId);
        Assert.Equal(3, run.Skipped.Count);
        Assert.Contains(run.Skipped, s => s.EndpointId == agentOnly.Id && s.Problem.Contains("Not managed"));
        // Without an Action1 agent the endpoint is Fleeto's to patch (0.9.0), and its agent is too old to install.
        Assert.Contains(run.Skipped, s => s.EndpointId == unknownToProduct.Id && s.Problem.Contains("Update the agent"));
        Assert.Contains(run.Skipped, s => s.EndpointId == compliant.Id && s.Problem.Contains("no missing updates"));
    }

    [Fact]
    public async Task One_user_and_one_endpoint_take_only_a_part_of_the_calls_every_client_shares()
    {
        var user = WebFixtureBase.Technician() with { UserId = Guid.NewGuid() };
        for (var i = 0; i < PatchService.MaxOpenSyncsPerUser; i++)
        {
            var (_, other) = await SeedAsync("PDL" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
            Assert.True((await Patches.RequestSyncAsync(user, other.Id)).Success);
        }

        var (client, endpoint) = await SeedAsync("PDM" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(endpoint, critical: 1, other: 0);
        Assert.Contains("already asked", (await Patches.RequestSyncAsync(user, endpoint.Id)).Problem);
        Assert.True((await Patches.RequestSyncAsync(user with { UserId = Guid.NewGuid() }, endpoint.Id)).Success);

        for (var i = 0; i < PatchService.MaxOpenDeploymentsPerEndpoint; i++)
        {
            Assert.Single((await Patches.StartDeploymentAsync(user, [endpoint.Id])).Value!.Deployments);
        }

        var full = await Patches.StartDeploymentAsync(user, [endpoint.Id]);
        Assert.Contains("still run on this endpoint", full.Problem ?? Assert.Single(full.Value!.Skipped).Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(PatchService.MaxOpenDeploymentsPerEndpoint, await db.PatchDeployments.CountAsync(d => d.ClientId == client.Id));
    }

    [Fact]
    public async Task A_run_over_two_clients_becomes_one_deployment_per_client_in_one_batch_and_is_audited()
    {
        var (first, firstEndpoint) = await SeedAsync("PD3" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var (second, secondEndpoint) = await SeedAsync("PD4" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(firstEndpoint, critical: 2, other: 0);
        await StoreStateAsync(secondEndpoint, critical: 0, other: 1);

        var result = await Patches.StartDeploymentAsync(WebFixture.Technician(), [firstEndpoint.Id, secondEndpoint.Id],
            autoReboot: true);

        var run = result.Value!;
        Assert.Equal(2, run.Deployments.Count);
        Assert.All(run.Deployments, d => Assert.Equal(run.BatchId, d.BatchId));
        Assert.All(run.Deployments, d => Assert.Equal(PatchDeploymentState.Requested, d.State));
        Assert.Contains(run.Deployments, d => d.ClientId == first.Id);
        Assert.Contains(run.Deployments, d => d.ClientId == second.Id);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var stored = await db.PatchDeployments.AsNoTracking().Where(d => d.BatchId == run.BatchId).ToListAsync();
        Assert.All(stored, d => Assert.True(d.AutoReboot));
        // Every deployment carries the organization of its own client, so the workers can never run it in another tenant.
        Assert.All(stored, d => Assert.StartsWith("org-", d.ExternalTenantId));
        var ids = stored.Select(d => d.Id.ToString()).ToList();
        Assert.Equal(2, await db.AuditEntries.AsNoTracking()
            .CountAsync(a => a.Action == AuditActions.PatchDeploymentStarted && a.TargetType == "PatchDeployment" && ids.Contains(a.TargetId)));
    }

    [Fact]
    public async Task The_history_Action1_logged_for_an_endpoint_comes_newest_first_and_never_to_another_client()
    {
        var (client, endpoint) = await SeedAsync("PH" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(endpoint, critical: 1, other: 0);
        var run = (await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id], autoReboot: false)).Value!;
        var deploymentId = Assert.Single(run.Deployments).Id;

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var target = await db.PatchDeploymentTargets.SingleAsync(t => t.DeploymentId == deploymentId);
            var at = new DateTime(2026, 9, 24, 13, 27, 0, DateTimeKind.Utc);
            db.PatchDeploymentSteps.AddRange(
                new PatchDeploymentStep { Id = Guid.NewGuid(), TargetId = target.Id, ClientId = client.Id, Position = 0, Time = at, Status = "Pending", Details = "Waiting for the endpoint to run the automation." },
                new PatchDeploymentStep { Id = Guid.NewGuid(), TargetId = target.Id, ClientId = client.Id, Position = 1, Time = at.AddMinutes(8), Operation = "Completed", Status = "Success", Details = "Automatic reboot was skipped due to configuration." });
            target.StepsReadAt = at.AddMinutes(9);
            await db.SaveChangesAsync();
        }

        var history = await Patches.GetHistoryAsync(WebFixture.Technician(), deploymentId, endpoint.Id);
        Assert.NotNull(history);
        Assert.Equal(["Completed", ""], history.Steps.Select(s => s.Operation));
        Assert.NotNull(history.ReadAt);

        var other = WebFixture.CallerWith(new RestrictedClientScope([Guid.NewGuid()]), FleetoRoles.Technician);
        Assert.Null(await Patches.GetHistoryAsync(other, deploymentId, endpoint.Id));
    }

    [Fact]
    public async Task A_failed_installation_by_Fleeto_that_installed_some_updates_shows_as_partly_installed()
    {
        var (client, endpoint) = await SeedAsync("PI" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(endpoint, critical: 1, other: 0);
        var run = (await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id], autoReboot: false)).Value!;
        var deploymentId = Assert.Single(run.Deployments).Id;
        Guid targetId;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var target = await db.PatchDeploymentTargets.SingleAsync(t => t.DeploymentId == deploymentId);
            targetId = target.Id;
            target.State = PatchDeploymentTargetState.Failed;
            db.PatchDeploymentSteps.AddRange(
                new PatchDeploymentStep { Id = Guid.NewGuid(), TargetId = target.Id, ClientId = client.Id, Position = 0, Operation = "Install", Status = "Succeeded", Details = "Intel Display Driver Update" },
                new PatchDeploymentStep { Id = Guid.NewGuid(), TargetId = target.Id, ClientId = client.Id, Position = 1, Operation = "Install", Status = "Failed", Details = "Intel System Driver Update" });
            await db.SaveChangesAsync();
        }

        // Action1 logs steps that succeed in a deployment that failed, so its history never makes one partly installed.
        Assert.False(Assert.Single(Assert.Single(await Patches.ListDeploymentsAsync(WebFixture.Technician(), endpoint.Id)).Targets).PartlyInstalled);
        Assert.False((await Patches.GetHistoryAsync(WebFixture.Technician(), deploymentId, endpoint.Id))!.PartlyInstalled);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.PatchDeployments.Where(d => d.Id == deploymentId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Engine, PatchEngine.Fleeto));
        }

        Assert.True(Assert.Single(Assert.Single(await Patches.ListDeploymentsAsync(WebFixture.Technician(), endpoint.Id)).Targets).PartlyInstalled);
        Assert.True((await Patches.GetHistoryAsync(WebFixture.Technician(), deploymentId, endpoint.Id))!.PartlyInstalled);

        // Nothing installed: an ordinary failure.
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.PatchDeploymentSteps.Where(s => s.TargetId == targetId && s.Status == "Succeeded").ExecuteDeleteAsync();
        }

        Assert.False(Assert.Single(Assert.Single(await Patches.ListDeploymentsAsync(WebFixture.Technician(), endpoint.Id)).Targets).PartlyInstalled);
        Assert.False((await Patches.GetHistoryAsync(WebFixture.Technician(), deploymentId, endpoint.Id))!.PartlyInstalled);
    }

    [Fact]
    public async Task Chosen_updates_are_stored_with_their_version_and_only_for_one_endpoint()
    {
        var code = "PD5" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        var (client, endpoint) = await SeedAsync(code);
        await StoreStateAsync(endpoint, critical: 1, other: 1,
            missing: [("Windows", PatchSeverity.Critical), ("Chrome", PatchSeverity.Important)]);
        var site = await _fixture.Database.CreateSiteAsync(client.Id, "Second " + Guid.NewGuid().ToString("N")[..6]);
        var other = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "OTHER");
        await StoreStateAsync(other, critical: 1, other: 0, missing: [("Windows", PatchSeverity.Critical)]);

        var chosen = await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id], ["Chrome"]);

        var deployment = Assert.Single(chosen.Value!.Deployments);
        Assert.Equal(PatchDeploymentScope.Specified, deployment.Scope);
        Assert.Equal(["Chrome 1.0"], deployment.UpdateNames);

        // The same choice across several endpoints is refused: the technician saw the list of one endpoint only.
        var several = await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id, other.Id], ["Windows"]);
        Assert.False(several.Success);
        Assert.Contains("one endpoint", several.Problem);

        // An update that is not missing on this endpoint is refused rather than sent on.
        var unknown = await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id], ["Reader"]);
        Assert.False(unknown.Success);
        Assert.Contains("no longer missing", unknown.Problem);
    }

    [Fact]
    public async Task Installing_the_Action1_agent_is_offered_only_with_a_link_and_starts_one_signed_job()
    {
        var code = "PD8" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        var (client, endpoint) = await SeedAsync(code);

        // Without an installer link the endpoint says it is not covered, and nothing can be started for it.
        var before = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(before!.CanInstallAgent);
        var refused = await Patches.InstallAgentAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(refused.Success);
        Assert.Contains("Settings, Integrations", refused.Problem);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var mapping = await db.IntegrationMappings.SingleAsync(m => m.ClientId == client.Id);
            mapping.AgentInstallerUrl = "https://app.eu.action1.com/agent/9f2c/Windows/agent.msi";
            await db.SaveChangesAsync();
        }

        // Not before an admin confirmed that the link belongs to the organization of the client.
        Assert.False((await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.CanInstallAgent);
        Assert.Equal(Fleeto.Core.Domain.Action1AgentInstall.NotConfirmedReason,
            (await Patches.InstallAgentAsync(WebFixture.Technician(), endpoint.Id)).Problem);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var mapping = await db.IntegrationMappings.SingleAsync(m => m.ClientId == client.Id);
            mapping.AgentInstallerConfirmedSha256 =
                Fleeto.Core.Domain.Action1AgentInstall.ConfirmationHash(client.Id, mapping.ExternalTenantId, mapping.AgentInstallerUrl);
            await db.SaveChangesAsync();
        }

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        Assert.True(view!.CanInstallAgent);

        Assert.True((await Patches.InstallAgentAsync(WebFixture.Technician(), endpoint.Id)).Success);

        await using var read = _fixture.Database.DbFactory.CreateSystem();
        var job = await read.Jobs.AsNoTracking().SingleAsync(j => j.EndpointId == endpoint.Id);
        Assert.Equal(JobType.Action1Agent, job.Type);
        Assert.Equal(JobState.PendingSignature, job.State);
        Assert.Equal(ScriptLanguage.PowerShell, job.Language);
        // Web names no script: it binds the job to the body of that link, and the signer writes it.
        Assert.Null(job.ScriptId);
        Assert.Equal(64, job.ScriptSha256.Length);
        Assert.True(await read.SigningRequests.AsNoTracking().AnyAsync(r => r.SubjectId == job.Id && r.Kind == SigningRequestKind.Job));

        // A second attempt while the first is on its way says so instead of installing twice.
        var again = await Patches.InstallAgentAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(again.Success);
        Assert.Contains("already on its way", again.Problem);
    }

    [Fact]
    public async Task A_read_only_user_cannot_install_the_Action1_agent()
    {
        var (_, endpoint) = await SeedAsync("PD9" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var caller = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);

        var result = await Patches.InstallAgentAsync(caller, endpoint.Id);

        Assert.False(result.Success);
        Assert.Equal(ServiceResult.ForbiddenProblem, result.Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Empty(await db.Jobs.AsNoTracking().Where(j => j.EndpointId == endpoint.Id).ToListAsync());
    }

    [Fact]
    public async Task A_client_restricted_caller_cannot_deploy_on_an_endpoint_of_another_client()
    {
        var (mine, _) = await SeedAsync("PD6" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var (_, theirs) = await SeedAsync("PD7" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(theirs, critical: 1, other: 0);
        var caller = WebFixtureBase.CallerWith(new RestrictedClientScope([mine.Id]), FleetoRoles.Technician);

        var result = await Patches.StartDeploymentAsync(caller, [theirs.Id]);

        Assert.False(result.Success);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Empty(await db.PatchDeployments.AsNoTracking().Where(d => d.ClientId == theirs.ClientId).ToListAsync());
        Assert.Empty(await Patches.ListDeploymentsAsync(caller, theirs.Id));
    }

    private async Task ReportAgentAsync(Endpoint endpoint, string action1Id)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        db.InventorySnapshots.Add(new InventorySnapshot
        {
            EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ReceivedAt = _fixture.Database.Time.GetUtcNow().UtcDateTime,
            Hash = Guid.NewGuid().ToString("N"), Action1AgentId = action1Id
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_sync_is_one_request_per_endpoint_a_minute_and_only_for_a_technician_or_admin()
    {
        var (_, endpoint) = await SeedAsync("PS1" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var readOnly = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Patches.RequestSyncAsync(readOnly, endpoint.Id)).Problem);

        Assert.True((await Patches.RequestSyncAsync(WebFixture.Technician(), endpoint.Id)).Success);
        // Asked again while it waits: the waiting request answers both.
        Assert.True((await Patches.RequestSyncAsync(WebFixture.Technician(), endpoint.Id)).Success);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var request = await db.PatchRequests.SingleAsync(r => r.EndpointId == endpoint.Id);
            Assert.Equal(PatchRequestKind.Sync, request.Kind);
            request.CompletedAt = request.RequestedAt;
            await db.SaveChangesAsync();
        }

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        Assert.Equal(PatchRequestKind.Sync, view!.LastRequest!.Kind);
        Assert.False(view.LastRequest.IsPending);

        var again = await Patches.RequestSyncAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(again.Success);
        Assert.Contains("less than a minute ago", again.Problem);
    }

    [Fact]
    public async Task A_sync_of_a_client_without_an_Action1_organization_is_refused()
    {
        var (_, endpoint) = await SeedAsync("PS2" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant(), mapped: false);

        var result = await Patches.RequestSyncAsync(WebFixture.Technician(), endpoint.Id);

        Assert.False(result.Success);
        Assert.Contains("Settings, Integrations", result.Problem);
    }

    [Fact]
    public async Task Removing_the_agent_of_an_endpoint_Action1_reports_goes_through_Action1_and_is_audited()
    {
        var (_, endpoint) = await SeedAsync("PR1" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(endpoint, critical: 0, other: 0);

        var result = await Patches.RemoveAgentAsync(WebFixture.Technician(), endpoint.Id);

        Assert.True(result is { Success: true, Value: true });
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var state = await db.EndpointPatchStates.AsNoTracking().SingleAsync(s => s.EndpointId == endpoint.Id);
        var request = await db.PatchRequests.AsNoTracking().SingleAsync(r => r.EndpointId == endpoint.Id);
        Assert.Equal((PatchRequestKind.RemoveAgent, state.ExternalTenantId, state.ExternalEndpointId),
            (request.Kind, request.ExternalTenantId, request.ExternalEndpointId));
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.PatchAgentRemovalRequested && a.TargetId == endpoint.Id.ToString()));
        Assert.Empty(await db.Jobs.AsNoTracking().Where(j => j.EndpointId == endpoint.Id).ToListAsync());

        var again = await Patches.RemoveAgentAsync(WebFixture.Technician(), endpoint.Id);
        Assert.Contains("already on its way", again.Problem);
    }

    [Fact]
    public async Task An_agent_Action1_does_not_report_is_not_installed_twice_and_is_removed_with_a_signed_job()
    {
        var (client, endpoint) = await SeedAsync("PR2" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var mapping = await db.IntegrationMappings.SingleAsync(m => m.ClientId == client.Id);
            mapping.AgentInstallerUrl = "https://app.eu.action1.com/agent/9f2c/Windows/agent.msi";
            mapping.AgentInstallerConfirmedSha256 =
                Fleeto.Core.Domain.Action1AgentInstall.ConfirmationHash(client.Id, mapping.ExternalTenantId, mapping.AgentInstallerUrl);
            await db.SaveChangesAsync();
        }

        await ReportAgentAsync(endpoint, Guid.NewGuid().ToString());

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(view!.CanInstallAgent);
        Assert.True(view.CanRemoveAgentByJob);
        var install = await Patches.InstallAgentAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(install.Success);
        Assert.Contains("already installed", install.Problem);

        var removal = await Patches.RemoveAgentAsync(WebFixture.Technician(), endpoint.Id);

        Assert.True(removal is { Success: true, Value: false });
        await using var read = _fixture.Database.DbFactory.CreateSystem();
        var job = await read.Jobs.AsNoTracking().SingleAsync(j => j.EndpointId == endpoint.Id);
        Assert.Equal((JobType.Action1AgentRemoval, JobState.PendingSignature), (job.Type, job.State));
        Assert.Equal(Fleeto.Core.Domain.ScriptLanguages.Sha256(Fleeto.Core.Domain.Action1AgentRemoval.Body()), job.ScriptSha256);
        Assert.True(await read.SigningRequests.AsNoTracking().AnyAsync(r => r.SubjectId == job.Id));
    }

    [Fact]
    public async Task Without_any_Action1_agent_there_is_nothing_to_remove()
    {
        var (_, endpoint) = await SeedAsync("PR3" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());

        var result = await Patches.RemoveAgentAsync(WebFixture.Technician(), endpoint.Id);

        Assert.False(result.Success);
        Assert.Contains("nothing to remove", result.Problem);
    }

    [Fact]
    public async Task The_schedule_shows_the_patch_policy_and_the_next_run_Action1_planned()
    {
        var (client, endpoint) = await SeedAsync("PSC" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await StoreStateAsync(endpoint, critical: 0, other: 0);

        // No patch policy: nothing is scheduled, and the tab says how to change that.
        var none = (await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.Schedule!;
        Assert.Null(none.PolicyName);
        Assert.True(none.ProblemNeedsAction);

        var now = _fixture.Database.Time.GetUtcNow().UtcDateTime;
        var policy = new PatchPolicy
        {
            Id = Guid.NewGuid(), Name = "Monday " + Guid.NewGuid().ToString("N")[..6], WeekDays = Fleeto.Core.Domain.WeekDays.Monday,
            EndpointLocalTime = false, AutoReboot = true, CreatedAt = now, UpdatedAt = now
        };
        var automation = new IntegrationAutomation
        {
            Id = Guid.NewGuid(), ClientId = client.Id, ExternalTenantId = "org", PatchPolicyId = policy.Id, CreatedAt = now, UpdatedAt = now
        };
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var integration = await db.Integrations.FirstAsync(i => i.Type == IntegrationType.Action1);
            // The tests share one integration, and another one may have left it switched off.
            (integration.Enabled, integration.RemovalRequestedAt) = (true, null);
            automation.IntegrationId = integration.Id;
            db.PatchPolicies.Add(policy);
            db.ClientPatchPolicies.Add(new ClientPatchPolicy { ClientId = client.Id, PatchPolicyId = policy.Id, CreatedAt = now });
            db.IntegrationAutomations.Add(automation);
            await db.SaveChangesAsync();
        }

        // Not in Action1 yet: Fleeto is still busy, which is not a problem anybody has to solve.
        var writing = (await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.Schedule!;
        Assert.Equal(policy.Name, writing.PolicyName);
        Assert.Null(writing.NextRunAt);
        Assert.False(writing.ProblemNeedsAction);
        Assert.Contains("writing the automation", writing.Problem);

        var next = new DateTime(2026, 12, 7, 20, 0, 0, DateTimeKind.Utc);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.IntegrationAutomations.Where(a => a.Id == automation.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.ExternalAutomationId, "automation-1").SetProperty(a => a.NextRunAt, next));
            await db.EndpointPatchStates.Where(s => s.EndpointId == endpoint.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.AutomationId, automation.Id));
        }

        var planned = (await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.Schedule!;
        Assert.Equal(next, planned.NextRunAt);
        Assert.Null(planned.Problem);
        Assert.True(planned.AutoReboot);
        Assert.Equal("Every Monday at 20:00 (UTC)", planned.Schedule);

        async Task<PatchScheduleView> WithAsync(bool enabled, DateTime? syncedAt, string? error, bool integrationOn = true)
        {
            await using (var db = _fixture.Database.DbFactory.CreateSystem())
            {
                await db.PatchPolicies.Where(p => p.Id == policy.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Enabled, enabled).SetProperty(p => p.UpdatedAt, now.AddHours(1)));
                await db.IntegrationAutomations.Where(a => a.Id == automation.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.SyncedAt, syncedAt).SetProperty(a => a.LastError, error));
                await db.Integrations.Where(i => i.Id == automation.IntegrationId).ExecuteUpdateAsync(u => u.SetProperty(i => i.Enabled, integrationOn));
            }

            return (await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.Schedule!;
        }

        // Switched off in Fleeto is not switched off in Action1: the tab says so until Action1 has the change.
        Assert.Contains("goes on with the last schedule", (await WithAsync(false, now, null)).Problem);
        var refused = (await WithAsync(false, now, "Action1 is not answering.")).Problem;
        Assert.Contains("has not reached Action1", refused);
        Assert.Contains("Action1 is not answering.", refused);
        Assert.Contains("so Action1 does not run it", (await WithAsync(false, now.AddHours(2), null)).Problem);
        Assert.Contains("goes on with the last schedule", (await WithAsync(true, now, null)).Problem);
        Assert.Null((await WithAsync(true, now.AddHours(2), null)).Problem);

        // Nor does switching off the integration stop anything there.
        var off = await WithAsync(true, now.AddHours(2), null, integrationOn: false);
        Assert.Contains("Action1 goes on with the last schedule", off.Problem);
        Assert.True(off.ProblemNeedsAction);
        await WithAsync(true, now.AddHours(2), null);
    }
}
