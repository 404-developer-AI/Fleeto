using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Handlers;
using Microsoft.EntityFrameworkCore;
using JobType = Fleeto.Core.Entities.JobType;

namespace Fleeto.Signer.Tests;

/// <summary>
/// The installation of a round of a patch policy of engine Fleeto (0.9.0 step 4): the signer composes it from the policy (restart,
/// notice, timeout, filters and the updates a deferral allows), never restarts a Proxmox VE host, and refuses a round whose policy is off,
/// no longer the endpoint's, whose moment is not an occurrence of the schedule, or that has nothing to install.
/// </summary>
[Collection(SignerCollection.Name)]
public sealed class PatchRoundJobTests
{
    private readonly SignerFixture _fixture;

    public PatchRoundJobTests(SignerFixture fixture) => _fixture = fixture;

    private DateTime RoundAt => new(_fixture.Now.Year, _fixture.Now.Month, _fixture.Now.Day, _fixture.Now.Hour, _fixture.Now.Minute, 0, DateTimeKind.Utc);

    private async Task<(Endpoint Endpoint, PatchPolicy Policy)> ScopeAsync(string osName = "Ubuntu 24.04.1 LTS", Action<PatchPolicy>? configure = null,
        bool link = true)
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.Managed, "LNX-PR");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, osName)
            .SetProperty(e => e.AgentVersion, PatchRules.MinimumInstallAgentVersion));
        db.InventorySnapshots.Add(new InventorySnapshot { EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ReceivedAt = _fixture.Now, Hash = "h" });
        db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
        {
            Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = "libssl3:amd64", Name = "libssl3",
            Version = "3.0.13-0ubuntu3.5", UpdateType = "Security Updates", FirstSeenAt = _fixture.Now.AddDays(-10),
            VersionSince = _fixture.Now.AddDays(-10), UpdatedAt = _fixture.Now
        });
        db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
        {
            Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = "curl:amd64", Name = "curl",
            Version = "8.5.0-2ubuntu10.6", UpdateType = "Regular Updates", FirstSeenAt = _fixture.Now.AddDays(-1), UpdatedAt = _fixture.Now
        });
        var policy = new PatchPolicy
        {
            Id = Guid.NewGuid(), ClientId = client.Id, Name = "Round " + Guid.NewGuid().ToString("N")[..8], Engine = PatchEngine.Fleeto,
            ScheduleKind = PatchScheduleKind.Weekly, WeekDays = WeekDays.All, StartMinute = RoundAt.Hour * 60 + RoundAt.Minute,
            EndpointLocalTime = false, RetryHours = 12, AutoReboot = true, RebootTimeoutMinutes = 20, InstallTimeoutMinutes = 90,
            CreatedAt = _fixture.Now, UpdatedAt = _fixture.Now
        };
        configure?.Invoke(policy);
        db.PatchPolicies.Add(policy);
        await db.SaveChangesAsync();
        if (link)
        {
            db.ClientPatchPolicies.Add(new ClientPatchPolicy { ClientId = client.Id, PatchPolicyId = policy.Id });
            await db.SaveChangesAsync();
        }

        return (await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id), policy);
    }

    private async Task<Job> RoundAsync(Endpoint endpoint, PatchPolicy policy, DateTime? roundAt = null)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var at = roundAt ?? RoundAt;
        var deployment = new PatchDeployment
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, BatchId = Guid.NewGuid(), Engine = PatchEngine.Fleeto, Scope = PatchDeploymentScope.PatchPolicy,
            AutoReboot = policy.AutoReboot, State = PatchDeploymentState.Running, PatchPolicyId = policy.Id, RoundAt = at,
            RequestedByUserId = PatchRounds.AutomaticInitiator, RequestedByName = PatchRounds.AutomaticInitiatorName(policy.Name), RequestedAt = _fixture.Now
        };
        var target = new PatchDeploymentTarget
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Hostname = endpoint.Hostname, UpdatedAt = _fixture.Now, DueAt = at
        };
        deployment.Targets.Add(target);
        db.PatchDeployments.Add(deployment);
        await db.SaveChangesAsync();
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = deployment.BatchId, Type = JobType.PatchInstall,
            ScriptName = PatchRules.InstallJobName, CreatedAt = _fixture.Now, ValidUntil = PatchRounds.ValidUntil(policy, at),
            InitiatedByUserId = PatchRounds.AutomaticInitiator, InitiatedByName = deployment.RequestedByName, PatchDeploymentId = deployment.Id,
            PatchDeploymentTargetId = target.Id
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    private async Task<Job> SignAsync(Job job)
    {
        await _fixture.ProcessAsync(SigningRequestKind.Job, job.ClientId, job.Id, [], "workers:patch-rounds");
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
    }

    [Fact]
    public async Task The_signer_composes_a_round_from_its_patch_policy()
    {
        var (endpoint, policy) = await ScopeAsync(configure: p => p.LinuxSecurityOnly = true);
        var signed = await SignAsync(await RoundAsync(endpoint, policy));

        Assert.Equal(JobState.Queued, signed.State);
        var payload = JobPayload.Parser.ParseFrom(signed.Payload);
        Assert.Equal(Protocol.Agent.V1.JobType.PatchInstall, payload.Type);
        var install = payload.PatchInstall;
        Assert.Equal(PatchInstallScope.AllMissing, install.Scope);
        Assert.True(install.Filter.SecurityOnly);
        Assert.False(install.Filter.RestrictToIds);
        Assert.Equal(PatchRestart.IfRequired, install.Restart);
        Assert.Equal(20u * 60, install.RestartNoticeSeconds);
        // A policy made before PATCHING.md section 17 lets nobody postpone, and the texts are the defaults of the agent.
        Assert.Equal(0u, install.RestartPostponeLimitSeconds);
        Assert.Equal((string.Empty, string.Empty, string.Empty), (install.RestartTitle, install.RestartPostponeLabel, install.RestartNowLabel));
        Assert.Equal(90u * 60, payload.TimeoutSeconds);
        Assert.Equal(90 * 60, signed.TimeoutSeconds);
    }

    [Fact]
    public async Task A_round_carries_the_postpone_limit_and_texts_of_its_policy_but_a_server_without_a_message_cannot_postpone()
    {
        var (endpoint, policy) = await ScopeAsync(configure: p =>
        {
            p.RebootMaxPostponeMinutes = 120;
            p.RebootTitle = " Updates ";
            p.RebootPostponeLabel = "Later";
            p.RebootNowLabel = "Now";
        });
        var install = JobPayload.Parser.ParseFrom((await SignAsync(await RoundAsync(endpoint, policy))).Payload).PatchInstall;
        Assert.Equal(20u * 60, install.RestartNoticeSeconds);
        Assert.Equal(120u * 60, install.RestartPostponeLimitSeconds);
        Assert.Equal(("Updates", "Later", "Now"), (install.RestartTitle, install.RestartPostponeLabel, install.RestartNowLabel));
        Assert.False(install.RestartServer);
        Assert.True(install.Round);

        var (server, silent) = await ScopeAsync(configure: p =>
        {
            p.RebootMaxPostponeMinutes = 120;
            p.RebootMessage = false;
        });
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == server.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.ClassOverride, EndpointClass.Server));
        }

        var quiet = JobPayload.Parser.ParseFrom((await SignAsync(await RoundAsync(server, silent))).Payload).PatchInstall;
        Assert.Equal(60u, quiet.RestartNoticeSeconds);
        Assert.Equal(0u, quiet.RestartPostponeLimitSeconds);
        Assert.True(quiet.RestartServer);
        Assert.False(quiet.RestartWarning);

        // With the message on a server gets the warning of its policy (PATCHING.md section 17.8), never postponing.
        var (warnedServer, warning) = await ScopeAsync(configure: p =>
        {
            p.RebootMaxPostponeMinutes = 120;
            p.ServerWarningMinutes = 15;
        });
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == warnedServer.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.ClassOverride, EndpointClass.Server));
        }

        var warned = JobPayload.Parser.ParseFrom((await SignAsync(await RoundAsync(warnedServer, warning))).Payload).PatchInstall;
        Assert.True(warned.RestartWarning);
        Assert.Equal(14u * 60, warned.RestartNoticeSeconds);
        Assert.Equal(0u, warned.RestartPostponeLimitSeconds);
    }

    [Fact]
    public async Task A_wait_after_release_lists_only_the_updates_old_enough_and_nothing_old_enough_is_refused()
    {
        var (endpoint, policy) = await ScopeAsync(configure: p => p.InstallDelayDays = 7);
        var install = JobPayload.Parser.ParseFrom((await SignAsync(await RoundAsync(endpoint, policy))).Payload).PatchInstall;
        Assert.True(install.Filter.RestrictToIds);
        Assert.Equal(["libssl3:amd64"], install.Filter.AllowedIds);
        Assert.Equal(["3.0.13-0ubuntu3.5"], install.Filter.AllowedVersions);

        var (young, youngPolicy) = await ScopeAsync(configure: p => p.InstallDelayDays = 30);
        var refused = await SignAsync(await RoundAsync(young, youngPolicy));
        Assert.Equal((JobState.Refused, JobHandler.RoundNothingReason), (refused.State, refused.RefusalReason));
    }

    [Fact]
    public async Task A_new_version_of_a_package_waits_again_and_filters_alone_name_no_versions()
    {
        var (renewed, policy) = await ScopeAsync(configure: p => p.InstallDelayDays = 7);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.EndpointMissingUpdates.Where(u => u.EndpointId == renewed.Id && u.Name == "libssl3").ExecuteUpdateAsync(s => s
                .SetProperty(u => u.Version, "3.0.13-0ubuntu3.6").SetProperty(u => u.VersionSince, _fixture.Now.AddDays(-1)));
        }

        var refused = await SignAsync(await RoundAsync(renewed, policy));
        Assert.Equal((JobState.Refused, JobHandler.RoundNothingReason), (refused.State, refused.RefusalReason));

        var (filtered, filteredPolicy) = await ScopeAsync(configure: p =>
        {
            p.Scope = PatchUpdateScope.Filtered;
            p.UpdateTypes = ["Security Updates"];
        });
        var install = JobPayload.Parser.ParseFrom((await SignAsync(await RoundAsync(filtered, filteredPolicy))).Payload).PatchInstall;
        Assert.Equal(["libssl3:amd64"], install.Filter.AllowedIds);
        Assert.Empty(install.Filter.AllowedVersions);
    }

    [Fact]
    public async Task A_round_never_restarts_a_Proxmox_VE_host()
    {
        var (host, policy) = await ScopeAsync("Proxmox VE 8.4.1");
        var install = JobPayload.Parser.ParseFrom((await SignAsync(await RoundAsync(host, policy))).Payload).PatchInstall;
        Assert.Equal(PatchRestart.Never, install.Restart);
    }

    [Fact]
    public async Task A_round_of_a_policy_that_is_off_no_longer_linked_or_at_another_moment_is_refused()
    {
        var (off, offPolicy) = await ScopeAsync();
        var offJob = await RoundAsync(off, offPolicy);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.PatchPolicies.Where(p => p.Id == offPolicy.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        }

        Assert.Equal(JobHandler.RoundPolicyReason, (await SignAsync(offJob)).RefusalReason);

        var (unlinked, unlinkedPolicy) = await ScopeAsync();
        var unlinkedJob = await RoundAsync(unlinked, unlinkedPolicy);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.ClientPatchPolicies.Where(l => l.PatchPolicyId == unlinkedPolicy.Id).ExecuteDeleteAsync();
        }

        Assert.Equal(JobHandler.RoundTargetReason, (await SignAsync(unlinkedJob)).RefusalReason);

        var (moved, movedPolicy) = await ScopeAsync();
        var movedJob = await RoundAsync(moved, movedPolicy, RoundAt.AddMinutes(-7));
        Assert.Equal(JobHandler.RoundScheduleReason, (await SignAsync(movedJob)).RefusalReason);
    }

    private async Task<(Endpoint Endpoint, PatchPolicy Policy)> WindowsAsync(Action<PatchPolicy>? configure = null)
    {
        var (endpoint, policy) = await ScopeAsync("Windows Server 2022 Standard", configure);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "windows"));
        return (await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id), policy);
    }

    private async Task<PatchInstallJob> InstallAsync(Endpoint endpoint, PatchPolicy policy)
    {
        var signed = await SignAsync(await RoundAsync(endpoint, policy));
        Assert.Equal(JobState.Queued, signed.State);
        return JobPayload.Parser.ParseFrom(signed.Payload).PatchInstall;
    }

    [Fact]
    public async Task A_round_on_Windows_searches_again_with_the_filters_of_its_policy()
    {
        var (plain, plainPolicy) = await WindowsAsync();
        var install = await InstallAsync(plain, plainPolicy);
        Assert.Equal((uint)PatchRules.MaxPasses, install.MaxPasses);
        Assert.Null(install.RepeatFilter);
        Assert.Null(install.Limits);

        var (filtered, filteredPolicy) = await WindowsAsync(p =>
        {
            p.Scope = PatchUpdateScope.Filtered;
            p.UpdateTypes = ["Security Updates", "Regular Updates"];
            p.ExcludedNames = ["*SQL Server*"];
            p.InstallDelayDays = 3;
        });
        install = await InstallAsync(filtered, filteredPolicy);
        Assert.Equal("libssl3:amd64", Assert.Single(install.Filter.AllowedIds));
        Assert.Empty(install.Filter.AllowedVersions);
        Assert.Equal((uint)PatchRules.MaxPasses, install.MaxPasses);
        Assert.Equal(["Security Updates", "Updates"], install.RepeatFilter.Classifications);
        Assert.Equal(["*SQL Server*"], install.RepeatFilter.ExcludedPatterns);
        Assert.Empty(install.RepeatFilter.Severities);
        Assert.Equal(_fixture.Now.AddDays(-3).Date.AddDays(1), install.RepeatFilter.ReleasedBefore.ToDateTime());
        // The agent judges its own first search by the same policy, so the list alone brings nothing in.
        Assert.Equal(["Security Updates", "Updates"], install.Limits.Classifications);
        Assert.Equal(["*SQL Server*"], install.Limits.ExcludedPatterns);
        Assert.Equal(install.RepeatFilter.ReleasedBefore, install.Limits.ReleasedBefore);
        Assert.False(install.RepeatFilter.RestrictToIds);
        Assert.False(install.RepeatFilter.IncludeDrivers);
    }

    [Fact]
    public void A_policy_whose_types_cannot_be_written_as_a_filter_searches_once()
    {
        var install = new PatchInstallJob();
        JobHandler.SetRepeat(install, new PatchPolicy { Scope = PatchUpdateScope.Filtered, UpdateTypes = ["Unknown"] }, _fixture.Now);
        Assert.Equal(0u, install.MaxPasses);
        Assert.Null(install.RepeatFilter);
    }

    [Fact]
    public void The_limits_of_a_round_hold_only_what_the_agent_can_judge()
    {
        var policy = new PatchPolicy
        {
            Scope = PatchUpdateScope.Filtered, UpdateTypes = ["Drivers", "Unknown"], Severities = ["Critical", "Unspecified"], ExcludedNames = ["linux-*", " "],
            InstallDelayDays = 5
        };
        var windows = new PatchInstallJob();
        JobHandler.SetLimits(windows, policy, linux: false, _fixture.Now);
        Assert.Equal(["Drivers", "Unknown"], windows.Limits.Classifications);
        Assert.Equal(["Critical", "Unspecified"], windows.Limits.Severities);
        Assert.Equal(["linux-*"], windows.Limits.ExcludedPatterns);
        Assert.NotNull(windows.Limits.ReleasedBefore);

        // On Linux the server decides the type, the severity and the wait with what it knows of the advisories.
        var linux = new PatchInstallJob();
        JobHandler.SetLimits(linux, policy, linux: true, _fixture.Now);
        Assert.Equal(["linux-*"], linux.Limits.ExcludedPatterns);
        Assert.Empty(linux.Limits.Classifications);
        Assert.Empty(linux.Limits.Severities);
        Assert.Null(linux.Limits.ReleasedBefore);
    }

    private async Task<(Endpoint Endpoint, Job Job)> FeatureRoundAsync(Action<PatchPolicy>? configure = null, string osName = "Windows 11 Pro",
        EndpointClass? classOverride = null)
    {
        var (endpoint, policy) = await ScopeAsync(osName, p =>
        {
            p.FeatureUpdateMaxVersion = "26H2";
            p.FeatureUpdateDelayDays = 0;
            configure?.Invoke(p);
        });
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "windows")
                .SetProperty(e => e.DetectedClass, EndpointClass.Workstation).SetProperty(e => e.ClassOverride, classOverride));
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = "up:1", Name = "Windows 11, version 26H2",
                IsFeatureUpdate = true, FirstSeenAt = _fixture.Now.AddDays(-1), UpdatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        var job = await RoundAsync(endpoint, policy);
        await using var update = _fixture.Database.DbFactory.CreateSystem();
        await update.PatchDeployments.Where(d => d.Id == job.PatchDeploymentId).ExecuteUpdateAsync(s => s.SetProperty(d => d.FeatureUpdate, true));
        return (endpoint, job);
    }

    [Fact]
    public async Task The_second_part_of_a_round_holds_only_the_new_version_of_Windows_its_policy_allows()
    {
        var (_, job) = await FeatureRoundAsync(p =>
        {
            p.Scope = PatchUpdateScope.Filtered;
            p.ExcludedNames = ["*Insider*"];
        });
        var signed = await SignAsync(job);
        Assert.Equal((JobState.Queued, PatchRules.InstallTimeoutSeconds), (signed.State, signed.TimeoutSeconds));
        var install = JobPayload.Parser.ParseFrom(signed.Payload).PatchInstall;
        Assert.Equal((PatchInstallScope.Specified, true, PatchRestart.IfRequired, 0u), (install.Scope, install.FeatureUpdate, install.Restart, install.MaxPasses));
        Assert.Equal("up:1", Assert.Single(install.Updates).Id);
        Assert.Equal((11u, "26H2"), (install.FeatureUpdateLimits.Product, install.FeatureUpdateLimits.MaxVersion));
        Assert.Equal(["*Insider*"], install.FeatureUpdateLimits.ExcludedPatterns);
        Assert.Equal(20u * 60, install.RestartNoticeSeconds);
    }

    [Fact]
    public async Task The_signer_refuses_a_new_version_the_policy_does_not_allow_or_on_a_server()
    {
        async Task RefusedAsync(Action<PatchPolicy>? configure = null, string osName = "Windows 11 Pro", EndpointClass? classOverride = null)
        {
            var signed = await SignAsync((await FeatureRoundAsync(configure, osName, classOverride)).Job);
            Assert.Equal((JobState.Refused, JobHandler.RoundFeatureUpdateReason), (signed.State, signed.RefusalReason));
        }

        await RefusedAsync(p => p.FeatureUpdateMaxVersion = null);
        await RefusedAsync(p => p.FeatureUpdateMaxVersion = "25H2");
        await RefusedAsync(p => p.FeatureUpdateDelayDays = 30);
        await RefusedAsync(osName: "Windows Server 2022 Standard");
        await RefusedAsync(classOverride: EndpointClass.Server);
    }

    [Fact]
    public async Task A_round_is_signed_once_per_endpoint_also_when_its_job_and_deployment_are_deleted()
    {
        var (endpoint, policy) = await ScopeAsync();
        var first = await SignAsync(await RoundAsync(endpoint, policy));
        Assert.Equal(JobState.Queued, first.State);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.Id == first.Id).ExecuteDeleteAsync();
            await db.PatchDeployments.Where(d => d.Id == first.PatchDeploymentId).ExecuteDeleteAsync();
        }

        var again = await SignAsync(await RoundAsync(endpoint, policy));

        Assert.Equal((JobState.Refused, JobHandler.RoundSignedReason), (again.State, again.RefusalReason));
    }

    [Fact]
    public async Task A_new_version_of_Windows_is_tried_three_times_in_ninety_days_whatever_became_of_the_jobs()
    {
        async Task<Job> AfterAsync(int attempts, int daysAgo)
        {
            var (endpoint, job) = await FeatureRoundAsync();
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            for (var i = 0; i < attempts; i++)
            {
                db.SignedPatchRounds.Add(new SignedPatchRound
                {
                    JobId = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, PatchPolicyId = Guid.NewGuid(), RoundAt = _fixture.Now,
                    FeatureUpdate = true, Attempt = 1, SignedAt = _fixture.Now.AddDays(-daysAgo)
                });
            }

            await db.SaveChangesAsync();
            return await SignAsync(job);
        }

        Assert.Equal(JobState.Queued, (await AfterAsync(2, 10)).State);
        Assert.Equal(FeatureUpdateRules.AttemptsNote, (await AfterAsync(3, 10)).RefusalReason);
        Assert.Equal(JobState.Queued, (await AfterAsync(3, 95)).State);
    }

    /// <summary>Ends the first job of a round as interrupted and writes the second one; a scan arrived <paramref name="scanMinutes"/> after that.</summary>
    private async Task<Job> SecondAttemptAsync(Endpoint endpoint, PatchPolicy policy, int? scanMinutes)
    {
        var first = await SignAsync(await RoundAsync(endpoint, policy));
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Jobs.Where(j => j.Id == first.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Lost)
            .SetProperty(j => j.Result, Core.Entities.JobResult.Interrupted).SetProperty(j => j.Interruption, Core.Entities.JobInterruption.EndpointRestarted)
            .SetProperty(j => j.CompletedAt, _fixture.Now));
        db.EndpointPatchStates.Add(new EndpointPatchState
        {
            EndpointId = endpoint.Id, ClientId = endpoint.ClientId, Engine = PatchEngine.Fleeto, UpdatedAt = _fixture.Now,
            ProductLastSeenAt = scanMinutes is { } minutes ? _fixture.Now.AddMinutes(minutes) : null
        });
        var second = new Job
        {
            Id = Guid.NewGuid(), ClientId = first.ClientId, EndpointId = first.EndpointId, BatchId = first.BatchId, Type = JobType.PatchInstall,
            ScriptName = first.ScriptName, CreatedAt = _fixture.Now, ValidUntil = first.ValidUntil, InitiatedByUserId = first.InitiatedByUserId,
            InitiatedByName = first.InitiatedByName, PatchDeploymentId = first.PatchDeploymentId, PatchDeploymentTargetId = first.PatchDeploymentTargetId,
            PatchAttempt = 2
        };
        db.Jobs.Add(second);
        await db.SaveChangesAsync();
        return second;
    }

    [Fact]
    public async Task A_second_attempt_is_signed_only_after_a_scan_since_the_interruption_and_while_the_policy_is_on()
    {
        var (endpoint, policy) = await ScopeAsync();
        var signed = await SignAsync(await SecondAttemptAsync(endpoint, policy, 1));
        Assert.Equal(JobState.Queued, signed.State);
        Assert.Equal(PatchInstallScope.AllMissing, JobPayload.Parser.ParseFrom(signed.Payload).PatchInstall.Scope);

        foreach (var scan in new int?[] { null, -1 })
        {
            var (early, earlyPolicy) = await ScopeAsync();
            Assert.Equal(JobHandler.RoundAttemptReason, (await SignAsync(await SecondAttemptAsync(early, earlyPolicy, scan))).RefusalReason);
        }

        var (off, offPolicy) = await ScopeAsync();
        var second = await SecondAttemptAsync(off, offPolicy, 1);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.PatchPolicies.Where(p => p.Id == offPolicy.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        Assert.Equal(JobHandler.RoundPolicyReason, (await SignAsync(second)).RefusalReason);
    }
}
