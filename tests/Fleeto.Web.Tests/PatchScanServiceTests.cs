using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// The Patches tab of an endpoint the Fleeto agent patches (0.9.0 step 1): it shows what the scans found without Action1 being set up,
/// an endpoint that was never scanned successfully is not counted as compliant, and "Scan now" is once per 15 minutes, audited, only
/// for a user with Sync patches on a managed endpoint whose engine is Fleeto and whose agent scans.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class PatchScanServiceTests
{
    private readonly WebFixture _fixture;

    public PatchScanServiceTests(WebFixture fixture) => _fixture = fixture;

    private PatchService Patches => _fixture.Services.GetRequiredService<PatchService>();

    private DateTime Now => _fixture.Database.Time.GetUtcNow().UtcDateTime;

    private async Task<(Client Client, Endpoint Endpoint)> LinuxAsync(EndpointTier tier = EndpointTier.Managed, string agentVersion = PatchScanRules.MinimumAgentVersion)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync("PS" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant());
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, tier, "LNX-" + client.Code);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, "Ubuntu 24.04.1 LTS").SetProperty(e => e.AgentVersion, agentVersion)
            .SetProperty(e => e.IsOnline, true));
        return (client, await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id));
    }

    private async Task StateAsync(Endpoint endpoint, DateTime? scannedAt, params string[] missing)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        db.EndpointPatchStates.Add(new EndpointPatchState
        {
            EndpointId = endpoint.Id, ClientId = endpoint.ClientId, Engine = PatchEngine.Fleeto, ScanTool = "apt", ProductLastSeenAt = scannedAt,
            MissingOther = missing.Length, UpdatedAt = Now, ScanProblem = scannedAt is null ? "Could not get the lock." : null
        });
        foreach (var name in missing)
        {
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = name + ":amd64", Name = name,
                Version = "2.0", InstalledVersion = "1.0", UpdateType = PatchScanRules.RegularType, Origin = "noble-updates", UpdatedAt = Now, FirstSeenAt = Now
            });
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_tab_shows_what_the_scan_found_without_Action1_being_set_up()
    {
        var (_, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, Now, "curl", "tzdata");

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);

        Assert.NotNull(view);
        Assert.True(view.ByFleeto);
        Assert.False(view.Configured);
        Assert.Null(view.ScanNote);
        Assert.Equal(["curl", "tzdata"], view.Missing.Select(m => m.Name));
        Assert.Equal("noble-updates", view.Missing[0].Origin);
        Assert.Equal(2, view.State!.MissingOther);
    }

    [Fact]
    public async Task An_older_agent_is_told_to_update_and_cannot_be_asked_to_scan()
    {
        var (_, endpoint) = await LinuxAsync(agentVersion: "0.8.0");

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        Assert.True(view!.ByFleeto);
        Assert.Contains(PatchScanRules.MinimumAgentVersion, view.ScanNote);

        var result = await Patches.RequestScanAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(result.Success);
        Assert.Contains("Update the agent", result.Problem);
    }

    [Fact]
    public async Task An_endpoint_never_scanned_successfully_is_not_counted_as_compliant()
    {
        var (client, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, null);

        var compliance = await Patches.GetComplianceAsync(WebFixture.Admin(), client.Id);
        Assert.Equal(0, compliance.Covered);

        var (other, scanned) = await LinuxAsync();
        await StateAsync(scanned, Now);
        compliance = await Patches.GetComplianceAsync(WebFixture.Admin(), other.Id);
        Assert.Equal((1, 1), (compliance.Covered, compliance.Compliant));
    }

    [Fact]
    public async Task Scan_now_is_once_per_15_minutes_audited_and_only_for_a_user_who_may_sync()
    {
        var (_, endpoint) = await LinuxAsync();

        Assert.False((await Patches.RequestScanAsync(WebFixture.CallerWith(Infrastructure.Data.SystemClientScope.Instance, FleetoRoles.ReadOnly),
            endpoint.Id)).Success);

        var first = await Patches.RequestScanAsync(WebFixture.Technician(), endpoint.Id);
        Assert.True(first.Success);
        Assert.True(first.Value);
        var again = await Patches.RequestScanAsync(WebFixture.Technician(), endpoint.Id);
        Assert.False(again.Success);
        Assert.Contains("less than 15 minutes ago", again.Problem);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var request = await db.PatchScanRequests.AsNoTracking().SingleAsync(r => r.EndpointId == endpoint.Id);
        Assert.Equal(Now + PatchScanRules.RequestLifetime, request.ExpiresAt, TimeSpan.FromSeconds(1));
        Assert.Equal(1, await db.AuditEntries.CountAsync(a => a.Action == AuditActions.PatchScanRequested && a.TargetId == endpoint.Id.ToString()));

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        Assert.Equal(PatchScanProgressKind.Waiting, view!.Scan!.Progress(Now).Kind);
    }

    [Fact]
    public async Task The_tab_follows_the_scan_the_agent_reports_and_says_how_long_the_last_one_took()
    {
        var (client, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, Now);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.PatchScanStatuses.Add(new EndpointPatchScanStatus
            {
                EndpointId = endpoint.Id, ClientId = client.Id, Phase = PatchScanPhase.Running, StartedAt = Now.AddMinutes(-12), UpdatedAt = Now.AddMinutes(-12)
            });
            db.PatchScans.Add(Scan(endpoint, Now.AddHours(-6), 95_000, null));
            // A scan that read nothing says nothing about how long a scan takes.
            db.PatchScans.Add(Scan(endpoint, Now.AddHours(-1), 7_200_000, "The scan took longer than 2 hours and was stopped."));
            await db.SaveChangesAsync();
        }

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        Assert.Equal(PatchScanProgressKind.Running, view!.Scan!.Progress(Now).Kind);
        Assert.Equal(TimeSpan.FromSeconds(95), view.Scan.LastDuration);

        // Another client never sees it.
        var (other, _) = await LinuxAsync();
        await using var scoped = _fixture.Database.DbFactory.Create(new Infrastructure.Data.RestrictedClientScope([other.Id]));
        Assert.Empty(await scoped.PatchScanStatuses.ToListAsync());
    }

    private static PatchScan Scan(Endpoint endpoint, DateTime receivedAt, int durationMs, string? problem) => new()
    {
        Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, AgentScanId = Guid.NewGuid(), ReceivedAt = receivedAt,
        DurationMs = durationMs, Tool = "apt", Problem = problem, ProcessedAt = receivedAt
    };

    [Fact]
    public async Task Scan_now_is_refused_on_an_agent_only_endpoint_and_one_Action1_patches()
    {
        var (_, agentOnly) = await LinuxAsync(EndpointTier.AgentOnly);
        Assert.False((await Patches.RequestScanAsync(WebFixture.Technician(), agentOnly.Id)).Success);

        var (_, action1) = await LinuxAsync();
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.InventorySnapshots.Add(new InventorySnapshot
            {
                EndpointId = action1.Id, ClientId = action1.ClientId, ReceivedAt = Now, Hash = "h", Action1AgentId = "a1-agent"
            });
            await db.SaveChangesAsync();
        }

        var result = await Patches.RequestScanAsync(WebFixture.Technician(), action1.Id);
        Assert.False(result.Success);
        Assert.Contains("Action1 patches this endpoint", result.Problem);
    }

    [Fact]
    public async Task A_Windows_endpoint_without_Action1_is_patched_by_Fleeto_and_says_where_it_searched()
    {
        var (_, endpoint) = await LinuxAsync();
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.OsPlatform, "windows").SetProperty(e => e.OsName, "Windows 11 Pro"));
            db.EndpointPatchStates.Add(new EndpointPatchState
            {
                EndpointId = endpoint.Id, ClientId = endpoint.ClientId, Engine = PatchEngine.Fleeto, ScanTool = "windows_update", ScanSource = "wsus",
                ScanSourceServer = "wsus01:8530", ProductLastSeenAt = Now, MissingCritical = 1, UpdatedAt = Now
            });
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = "a:201", Name = "2026-10 Cumulative Update",
                KbNumber = "KB5031354", Severity = PatchSeverity.Critical, UpdateType = "Security Updates", SizeBytes = 812_000_000, Downloaded = true,
                UpdatedAt = Now, FirstSeenAt = Now
            });
            await db.SaveChangesAsync();
        }

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);

        Assert.True(view!.ByFleeto);
        Assert.Null(view.ScanNote);
        Assert.Equal("WSUS (wsus01:8530)", PatchScanRules.DescribeSource(view.State!.ScanSource, view.State.ScanSourceServer));
        var update = Assert.Single(view.Missing);
        Assert.Equal(("KB5031354", 812_000_000L, true), (update.KbNumber, update.SizeBytes!.Value, update.Downloaded));
        Assert.True((await Patches.RequestScanAsync(WebFixture.Technician(), endpoint.Id)).Success);
    }

    [Fact]
    public async Task A_deployment_by_Fleeto_writes_one_bound_installation_job_per_endpoint_and_asks_for_its_signature()
    {
        var (_, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, Now, "curl", "tzdata");

        var started = await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id], ["curl:amd64"], autoReboot: true);

        Assert.True(started.Success, started.Problem);
        var view = Assert.Single(started.Value!.Deployments);
        Assert.Equal((PatchEngine.Fleeto, PatchDeploymentScope.Specified, PatchDeploymentState.Running), (view.Engine, view.Scope, view.State));
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var target = await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.DeploymentId == view.Id);
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == target.JobId);
        Assert.Equal((JobType.PatchInstall, JobState.PendingSignature, view.Id, target.Id),
            (job.Type, job.State, job.PatchDeploymentId!.Value, job.PatchDeploymentTargetId!.Value));
        Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == job.Id && r.Kind == SigningRequestKind.Job));
        Assert.Equal("curl:amd64", (await db.PatchDeploymentUpdates.AsNoTracking().SingleAsync(u => u.DeploymentId == view.Id)).ExternalUpdateId);

        // A second installation while the first is on its way is skipped with the reason.
        var again = await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id]);
        Assert.False(again.Success);
        Assert.Contains("already on its way", again.Problem);
    }

    [Fact]
    public async Task A_deployment_by_Fleeto_skips_an_endpoint_whose_agent_cannot_install_and_one_whose_last_scan_found_nothing()
    {
        var (_, old) = await LinuxAsync(agentVersion: "0.8.0");
        var (_, clean) = await LinuxAsync();
        await StateAsync(clean, Now);

        var started = await Patches.StartDeploymentAsync(WebFixture.Technician(), [old.Id, clean.Id]);

        Assert.False(started.Success);
        Assert.Contains("Nothing was deployed", started.Problem);
    }

    [Fact]
    public async Task The_tab_says_why_the_patch_state_of_a_scan_is_not_current()
    {
        var (_, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, Now);
        Assert.Null((await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.NotCurrentReason);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var state = db.EndpointPatchStates.Where(s => s.EndpointId == endpoint.Id);
        await state.ExecuteUpdateAsync(s => s.SetProperty(x => x.ScanFailingSince, Now).SetProperty(x => x.ScanProblem, "dpkg was interrupted."));
        var failing = (await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!;
        Assert.True(failing.State!.IsCompliant);
        Assert.Contains("dpkg was interrupted.", failing.NotCurrentReason);

        // The scans stay away without a problem, for example because the endpoint is switched off.
        var old = Now - PatchScanRules.StaleAfter - TimeSpan.FromHours(1);
        await state.ExecuteUpdateAsync(s => s.SetProperty(x => x.ScanFailingSince, (DateTime?)null).SetProperty(x => x.ScanProblem, (string?)null)
            .SetProperty(x => x.ProductLastSeenAt, old));
        Assert.Contains("No scan read the updates", (await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.NotCurrentReason);
    }

    [Fact]
    public async Task An_endpoint_whose_scans_fail_is_not_up_to_date_and_its_deployment_goes_on()
    {
        var (_, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, Now);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.EndpointPatchStates.Where(s => s.EndpointId == endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ScanFailingSince, Now).SetProperty(x => x.ScanProblem, "dpkg was interrupted."));
        }

        var started = await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id]);
        Assert.True(started.Success, started.Problem);
    }

    [Fact]
    public async Task A_patch_policy_of_engine_Fleeto_is_saved_with_its_options_and_the_tab_shows_its_next_round()
    {
        var (client, endpoint) = await LinuxAsync();
        var policies = _fixture.Services.GetRequiredService<PatchPolicyService>();
        var input = new PatchPolicyInput("Fleeto " + client.Code, null, true, PatchScheduleKind.Weekly, WeekDays.All, 1, 2, DayOfWeek.Tuesday, 20 * 60,
            false, PatchUpdateScope.All, [], [], [], [], [], false, 3, true, true, null, 30, 12, Engine: PatchEngine.Fleeto, LinuxSecurityOnly: true,
            TurnOffDistributionUpdates: true, RandomDelayMinutes: 0);

        // What only Action1 has is refused for Fleeto.
        var refused = await policies.CreateAsync(WebFixture.Admin(), client.Id, input with { RequireApproval = true });
        Assert.False(refused.Success);

        var created = await policies.CreateAsync(WebFixture.Admin(), client.Id, input);
        Assert.True(created.Success, created.Problem);
        var saved = await policies.GetAsync(WebFixture.Admin(), created.Value);
        Assert.Equal((PatchEngine.Fleeto, true, true, 0), (saved!.Engine, saved.LinuxSecurityOnly, saved.TurnOffDistributionUpdates, saved.RandomDelayMinutes));

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            db.ClientPatchPolicies.Add(new ClientPatchPolicy { ClientId = client.Id, PatchPolicyId = created.Value });
            await db.SaveChangesAsync();
        }

        var view = await Patches.GetAsync(WebFixture.Technician(), endpoint.Id);
        var rounds = view!.Rounds;
        Assert.NotNull(rounds);
        Assert.Equal(("UTC", true), (rounds!.Zone, rounds.Enabled));
        Assert.NotNull(rounds.NextRound);
        Assert.Null(rounds.LastRoundAt);

        // A change of a switch that reaches the agent signs the configurations again.
        var configsBefore = await CountConfigChangesAsync();
        Assert.True((await policies.UpdateAsync(WebFixture.Admin(), created.Value, input with { TurnOffDistributionUpdates = false })).Success);
        Assert.True(await CountConfigChangesAsync() > configsBefore);
        var list = await policies.ListAsync(WebFixture.Admin());
        Assert.Equal(PatchEngine.Fleeto, list.Single(p => p.Id == created.Value).Engine);
    }

    [Fact]
    public async Task Postponing_the_restart_is_saved_for_Fleeto_and_dropped_for_Action1_and_a_deployment_keeps_its_switch()
    {
        var (client, endpoint) = await LinuxAsync();
        var policies = _fixture.Services.GetRequiredService<PatchPolicyService>();
        var input = new PatchPolicyInput("Postpone " + client.Code, null, true, PatchScheduleKind.Weekly, WeekDays.All, 1, 2, DayOfWeek.Tuesday, 20 * 60,
            false, PatchUpdateScope.All, [], [], [], [], [], false, 0, true, true, null, 15, 12, Engine: PatchEngine.Fleeto,
            RebootMaxPostponeMinutes: 90, RebootTitle: " Herstart nodig ", RebootPostponeLabel: "Later", RebootNowLabel: "Nu");

        Assert.False((await policies.CreateAsync(WebFixture.Admin(), client.Id, input with { RebootMaxPostponeMinutes = 1430 })).Success);
        Assert.False((await policies.CreateAsync(WebFixture.Admin(), client.Id, input with { ServerWarningMinutes = 300 })).Success);
        var created = await policies.CreateAsync(WebFixture.Admin(), client.Id, input with { ServerWarningMinutes = 30 });
        Assert.True(created.Success, created.Problem);
        var saved = await policies.GetAsync(WebFixture.Admin(), created.Value);
        Assert.Equal((90, "Herstart nodig", "Later", "Nu"), (saved!.RebootMaxPostponeMinutes, saved.RebootTitle, saved.RebootPostponeLabel, saved.RebootNowLabel));
        Assert.Equal(30, saved.ServerWarningMinutes);

        // Switching the policy to Action1 drops what only Fleeto has, so it stays valid.
        Assert.True((await policies.UpdateAsync(WebFixture.Admin(), created.Value, input with { Engine = PatchEngine.Action1 })).Success);
        var action1 = await policies.GetAsync(WebFixture.Admin(), created.Value);
        Assert.Equal((0, (string?)null), (action1!.RebootMaxPostponeMinutes, action1.RebootTitle));

        await StateAsync(endpoint, Now, "curl");
        var started = await Patches.StartDeploymentAsync(WebFixture.Technician(), [endpoint.Id], autoReboot: true, allowRestartPostpone: false,
            warnServerUsers: false);
        Assert.True(started.Success, started.Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var deployment = await db.PatchDeployments.AsNoTracking().SingleAsync(d => d.Id == started.Value!.Deployments[0].Id);
        Assert.False(deployment.AllowRestartPostpone);
        Assert.False(deployment.WarnServerUsers);
        Assert.True(deployment.FollowUntil > Now + PatchRules.InstallValidity + PatchRules.RestartWaitAllowance);
    }

    private async Task<int> CountConfigChangesAsync()
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.ConfigChangeEvents.CountAsync();
    }

    private async Task<Endpoint> WithFeatureUpdateAsync(string osName, EndpointClass endpointClass)
    {
        var (_, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, Now);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.OsPlatform, "windows").SetProperty(e => e.OsName, osName).SetProperty(e => e.DetectedClass, endpointClass));
        foreach (var feature in new[] { true, false })
        {
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = feature ? "up:1" : "kb:1",
                Name = feature ? "Windows, new version" : "Cumulative Update", IsFeatureUpdate = feature, UpdatedAt = Now, FirstSeenAt = Now
            });
        }

        await db.SaveChangesAsync();
        return endpoint;
    }

    [Fact]
    public async Task A_feature_update_is_shown_apart_and_deployed_alone_on_a_workstation_only()
    {
        var workstation = await WithFeatureUpdateAsync("Windows 11 Pro", EndpointClass.Workstation);
        var view = await Patches.GetAsync(WebFixture.Technician(), workstation.Id);
        Assert.Equal("kb:1", Assert.Single(view!.MissingUpdates).Id);
        Assert.Equal("up:1", Assert.Single(view.FeatureUpdates).Id);
        Assert.Null(view.FeatureUpdateNote);

        var together = await Patches.StartDeploymentAsync(WebFixture.Technician(), [workstation.Id], ["up:1", "kb:1"]);
        Assert.False(together.Success);
        Assert.Contains("on its own", together.Problem);
        Assert.True((await Patches.StartDeploymentAsync(WebFixture.Technician(), [workstation.Id], ["up:1"])).Success);

        var server = await WithFeatureUpdateAsync("Windows Server 2022 Standard", EndpointClass.Server);
        Assert.Contains("never installed on a server", (await Patches.GetAsync(WebFixture.Technician(), server.Id))!.FeatureUpdateNote);
        var refused = await Patches.StartDeploymentAsync(WebFixture.Technician(), [server.Id], ["up:1"]);
        Assert.False(refused.Success);
        Assert.Contains("never installed on a server", refused.Problem);
    }

    [Fact]
    public async Task The_tab_says_that_the_operating_system_gets_no_security_updates_any_more()
    {
        var (_, endpoint) = await LinuxAsync();
        await StateAsync(endpoint, Now);
        Assert.Null((await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.SupportNote);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsName, "Ubuntu 14.04.6 LTS"));
            await db.EndOfLifeReleases.Where(r => r.Product == EndOfLifeProduct.Ubuntu && r.Release == "14.04").ExecuteDeleteAsync();
            db.EndOfLifeReleases.Add(new EndOfLifeReleaseRecord
            {
                Product = EndOfLifeProduct.Ubuntu, Release = "14.04", Label = "14.04 'Trusty Tahr' (LTS)", EndOfLifeOn = new DateOnly(2019, 4, 25), FetchedAt = Now
            });
            await db.SaveChangesAsync();
        }

        Assert.Contains("no security updates since 2019-04-25", (await Patches.GetAsync(WebFixture.Technician(), endpoint.Id))!.SupportNote);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.EndOfLifeReleases.Where(r => r.Product == EndOfLifeProduct.Ubuntu && r.Release == "14.04").ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task The_tab_says_what_the_rounds_do_with_a_feature_update()
    {
        var workstation = await WithFeatureUpdateAsync("Windows 11 Pro", EndpointClass.Workstation);
        async Task<string> PlanAsync() => (await Patches.GetAsync(WebFixture.Technician(), workstation.Id))!.FeatureUpdatePlans!["up:1"];
        Assert.Contains("No round installs it", await PlanAsync());

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.EndpointMissingUpdates.Where(u => u.EndpointId == workstation.Id && u.IsFeatureUpdate)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Name, "Windows 11, version 26H2"));
            var policy = new PatchPolicy
            {
                Id = Guid.NewGuid(), ClientId = workstation.ClientId, Name = "Feature " + Guid.NewGuid().ToString("N")[..8], Engine = PatchEngine.Fleeto,
                Enabled = true, WeekDays = WeekDays.Wednesday, FeatureUpdateMaxVersion = "26H2", FeatureUpdateDelayDays = 0, CreatedAt = Now, UpdatedAt = Now
            };
            db.PatchPolicies.Add(policy);
            await db.SaveChangesAsync();
            await db.ClientPatchPolicies.Where(l => l.ClientId == workstation.ClientId).ExecuteDeleteAsync();
            db.ClientPatchPolicies.Add(new ClientPatchPolicy { ClientId = workstation.ClientId, PatchPolicyId = policy.Id });
            await db.SaveChangesAsync();
        }

        Assert.Contains("installs it, after the other updates", await PlanAsync());
    }
}
