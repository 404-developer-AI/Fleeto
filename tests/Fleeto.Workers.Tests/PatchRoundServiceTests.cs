using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Workers.Integrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Workers.Tests;

/// <summary>
/// The rounds of a patch policy of engine Fleeto (0.9.0 step 4): an occurrence becomes one deployment per client with a target per
/// endpoint the policy applies to, only after the workers first saw the policy; each target gets its job without a user when its turn
/// came; an endpoint whose agent is too old or whose last scan found nothing is answered at once; a round runs once per occurrence; the
/// "Scheduled patching" check counts from when the policy first scheduled the endpoint; and the database refuses a round job of a
/// policy that is off or for Action1.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class PatchRoundServiceTests
{
    private readonly WorkersFixture _fixture;

    public PatchRoundServiceTests(WorkersFixture fixture) => _fixture = fixture;

    private async Task<(Endpoint Endpoint, PatchPolicy Policy)> ScopeAsync(string agentVersion = PatchRules.MinimumInstallAgentVersion,
        PatchEngine engine = PatchEngine.Fleeto)
    {
        await _fixture.Db.LoadTestLicenseAsync(1000);
        var (client, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "LNX-" + Guid.NewGuid().ToString("N")[..6], EndpointClass.Server);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, "Ubuntu 24.04.1 LTS").SetProperty(e => e.AgentVersion, agentVersion));
        db.InventorySnapshots.Add(new InventorySnapshot { EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ReceivedAt = _fixture.Now, Hash = "h" });
        // Every day, a minute from now in UTC: the round comes once the clock passes it.
        var start = _fixture.Now.AddMinutes(1);
        var policy = new PatchPolicy
        {
            Id = Guid.NewGuid(), ClientId = client.Id, Name = "Round " + Guid.NewGuid().ToString("N")[..8], Engine = engine,
            ScheduleKind = PatchScheduleKind.Weekly, WeekDays = WeekDays.All, StartMinute = start.Hour * 60 + start.Minute,
            EndpointLocalTime = false, RetryHours = 6, RandomDelayMinutes = 0, CreatedAt = _fixture.Now, UpdatedAt = _fixture.Now
        };
        db.PatchPolicies.Add(policy);
        await db.SaveChangesAsync();
        db.ClientPatchPolicies.Add(new ClientPatchPolicy { ClientId = client.Id, PatchPolicyId = policy.Id });
        await db.SaveChangesAsync();
        return (await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id), policy);
    }

    private async Task<PatchDeployment?> RoundOfAsync(PatchPolicy policy)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.PatchDeployments.AsNoTracking().Include(d => d.Targets).SingleOrDefaultAsync(d => d.PatchPolicyId == policy.Id);
    }

    [Fact]
    public async Task An_occurrence_after_the_policy_was_first_seen_becomes_a_round_and_its_endpoint_gets_a_job_without_a_user()
    {
        var (endpoint, policy) = await ScopeAsync();
        var rounds = _fixture.PatchRounds();

        await rounds.StartRoundsAsync(CancellationToken.None);
        Assert.Null(await RoundOfAsync(policy));

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(2));
        await rounds.StartRoundsAsync(CancellationToken.None);
        await rounds.StartRoundsAsync(CancellationToken.None);
        var round = await RoundOfAsync(policy);
        Assert.NotNull(round);
        Assert.Equal((PatchEngine.Fleeto, PatchDeploymentScope.PatchPolicy, PatchRounds.AutomaticInitiator),
            (round!.Engine, round.Scope, round.RequestedByUserId));
        var target = Assert.Single(round.Targets);
        Assert.Equal((endpoint.Id, PatchDeploymentTargetState.Pending), (target.EndpointId, target.State));
        Assert.NotNull(target.DueAt);

        await rounds.StartJobsAsync(CancellationToken.None);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.PatchDeploymentTargetId == target.Id);
        Assert.Equal((JobType.PatchInstall, JobState.PendingSignature, PatchRounds.AutomaticInitiator, round.Id),
            (job.Type, job.State, job.InitiatedByUserId, job.PatchDeploymentId!.Value));
        Assert.Equal(PatchRounds.ValidUntil(policy, round.RoundAt!.Value), job.ValidUntil, TimeSpan.FromSeconds(1));
        Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == job.Id && r.Kind == SigningRequestKind.Job));
        Assert.Equal(job.Id, (await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == target.Id)).JobId);
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == Core.Interfaces.AuditActions.PatchRoundStarted && a.TargetId == round.Id.ToString()));

        // A pending endpoint of a round without its job yet is not "gone" to the follower; with its job it follows the job.
        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);
        Assert.Equal(PatchDeploymentTargetState.Pending, (await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == target.Id)).State);
    }

    [Fact]
    public async Task A_round_missed_while_the_policy_was_off_does_not_start_when_it_is_switched_on()
    {
        var (_, policy) = await ScopeAsync();
        var rounds = _fixture.PatchRounds();
        await rounds.StartRoundsAsync(CancellationToken.None);
        async Task SwitchAsync(bool on)
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.PatchPolicies.Where(p => p.Id == policy.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, on));
        }

        await SwitchAsync(false);
        await rounds.StartRoundsAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromHours(2));
        await rounds.StartRoundsAsync(CancellationToken.None);
        await SwitchAsync(true);
        await rounds.StartRoundsAsync(CancellationToken.None);
        await rounds.StartRoundsAsync(CancellationToken.None);
        Assert.Null(await RoundOfAsync(policy));

        // The next one starts as always.
        _fixture.Db.Time.Advance(TimeSpan.FromHours(23));
        await rounds.StartRoundsAsync(CancellationToken.None);
        Assert.NotNull(await RoundOfAsync(policy));
    }

    [Fact]
    public async Task A_policy_that_was_looked_at_until_a_time_in_the_future_counts_from_now()
    {
        var (_, policy) = await ScopeAsync();
        var rounds = _fixture.PatchRounds();
        await rounds.StartRoundsAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.PatchRoundStates.Where(s => s.PatchPolicyId == policy.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CheckedUntil, _fixture.Now.AddDays(40)));
        }

        await rounds.StartRoundsAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(2));
        await rounds.StartRoundsAsync(CancellationToken.None);
        Assert.NotNull(await RoundOfAsync(policy));
    }

    [Fact]
    public async Task An_endpoint_whose_agent_cannot_install_or_whose_scan_found_nothing_is_answered_at_once()
    {
        var (old, oldPolicy) = await ScopeAsync(agentVersion: "0.8.0");
        var (clean, cleanPolicy) = await ScopeAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.EndpointPatchStates.Add(new EndpointPatchState
            {
                EndpointId = clean.Id, ClientId = clean.ClientId, Engine = PatchEngine.Fleeto, ProductLastSeenAt = _fixture.Now, UpdatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        var rounds = _fixture.PatchRounds();
        await rounds.StartRoundsAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(2));
        await rounds.StartRoundsAsync(CancellationToken.None);

        var tooOld = Assert.Single((await RoundOfAsync(oldPolicy))!.Targets);
        Assert.Equal(PatchDeploymentTargetState.Unknown, tooOld.State);
        Assert.Contains("Update the agent", tooOld.Message);
        var nothing = Assert.Single((await RoundOfAsync(cleanPolicy))!.Targets);
        Assert.Equal((PatchDeploymentTargetState.Succeeded, PatchRounds.NothingToInstallMessage), (nothing.State, nothing.Message));

        // The round of the clean endpoint ends, and "Scheduled patching" counts from the policy.
        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);
        Assert.Equal(PatchDeploymentState.Completed, (await RoundOfAsync(cleanPolicy))!.State);
        await rounds.TrackScheduledAsync(CancellationToken.None);
        await using var check = _fixture.Db.DbFactory.CreateSystem();
        var state = await check.EndpointPatchStates.AsNoTracking().SingleAsync(s => s.EndpointId == clean.Id);
        Assert.Equal(cleanPolicy.Id, state.ScheduledPolicyId);
        Assert.NotNull(state.ScheduledSince);
    }

    [Fact]
    public async Task A_policy_for_Action1_starts_no_round_and_the_database_refuses_a_round_job_of_it()
    {
        var (endpoint, policy) = await ScopeAsync(engine: PatchEngine.Action1);
        var rounds = _fixture.PatchRounds();
        await rounds.StartRoundsAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(2));
        await rounds.StartRoundsAsync(CancellationToken.None);
        Assert.Null(await RoundOfAsync(policy));

        // A round the workers would write for it anyway: the job is refused.
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var deployment = new PatchDeployment
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, BatchId = Guid.NewGuid(), Engine = PatchEngine.Fleeto, Scope = PatchDeploymentScope.PatchPolicy,
            State = PatchDeploymentState.Running, PatchPolicyId = policy.Id, RoundAt = _fixture.Now, RequestedByUserId = PatchRounds.AutomaticInitiator,
            RequestedByName = "Fleeto", RequestedAt = _fixture.Now
        };
        var target = new PatchDeploymentTarget { Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Hostname = endpoint.Hostname, UpdatedAt = _fixture.Now };
        deployment.Targets.Add(target);
        db.PatchDeployments.Add(deployment);
        await db.SaveChangesAsync();
        db.Jobs.Add(new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = deployment.BatchId, Type = JobType.PatchInstall,
            ScriptName = PatchRules.InstallJobName, CreatedAt = _fixture.Now, ValidUntil = _fixture.Now.AddHours(1),
            InitiatedByUserId = PatchRounds.AutomaticInitiator, InitiatedByName = "Fleeto", PatchDeploymentId = deployment.Id, PatchDeploymentTargetId = target.Id
        });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("42501", Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    /// <summary>A workstation offered Windows 11 26H2 and, with <paramref name="other"/>, one ordinary update; its round has started.</summary>
    private async Task<(Endpoint Endpoint, PatchPolicy Policy, PatchRoundService Rounds)> FeatureRoundAsync(bool other = true, int attempts = 0,
        string? maxVersion = "26H2")
    {
        var (endpoint, policy) = await ScopeAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.PatchPolicies.Where(p => p.Id == policy.Id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.FeatureUpdateMaxVersion, maxVersion).SetProperty(p => p.FeatureUpdateDelayDays, 0));
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.OsPlatform, "windows").SetProperty(e => e.OsName, "Windows 11 Pro").SetProperty(e => e.DetectedClass, EndpointClass.Workstation));
            db.EndpointPatchStates.Add(new EndpointPatchState
            {
                EndpointId = endpoint.Id, ClientId = endpoint.ClientId, Engine = PatchEngine.Fleeto, ProductLastSeenAt = _fixture.Now, UpdatedAt = _fixture.Now
            });
            foreach (var feature in other ? new[] { true, false } : [true])
            {
                db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
                {
                    Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = feature ? "up:1" : "kb:1",
                    Name = feature ? "Windows 11, version 26H2" : "Cumulative Update", IsFeatureUpdate = feature, FirstSeenAt = _fixture.Now, UpdatedAt = _fixture.Now
                });
            }

            for (var i = 1; i <= attempts; i++)
            {
                var earlier = new PatchDeployment
                {
                    Id = Guid.NewGuid(), ClientId = endpoint.ClientId, BatchId = Guid.NewGuid(), Engine = PatchEngine.Fleeto, FeatureUpdate = true,
                    Scope = PatchDeploymentScope.PatchPolicy, State = PatchDeploymentState.Completed, PatchPolicyId = Guid.NewGuid(),
                    RoundAt = _fixture.Now.AddDays(-7 * i), RequestedByName = "Fleeto", RequestedAt = _fixture.Now.AddDays(-7 * i)
                };
                earlier.Targets.Add(new PatchDeploymentTarget
                {
                    Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Hostname = endpoint.Hostname, JobId = Guid.NewGuid(),
                    State = PatchDeploymentTargetState.Failed, UpdatedAt = _fixture.Now
                });
                db.PatchDeployments.Add(earlier);
            }

            await db.SaveChangesAsync();
        }

        var rounds = _fixture.PatchRounds();
        await rounds.StartRoundsAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(2));
        await rounds.StartRoundsAsync(CancellationToken.None);
        await rounds.StartJobsAsync(CancellationToken.None);
        return (endpoint, policy, rounds);
    }

    private async Task<PatchDeploymentTarget?> PartOfRoundAsync(PatchPolicy policy, bool feature)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return (await db.PatchDeployments.AsNoTracking().Include(d => d.Targets)
            .SingleOrDefaultAsync(d => d.PatchPolicyId == policy.Id && d.FeatureUpdate == feature))?.Targets.Single();
    }

    private async Task EndOrdinaryAsync(PatchPolicy policy, PatchDeploymentTargetState state, PatchTargetRestart? restart = null)
    {
        var target = await PartOfRoundAsync(policy, feature: false);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.PatchDeploymentTargets.Where(t => t.Id == target!.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, state).SetProperty(t => t.Restart, restart));
    }

    [Theory]
    [InlineData(PatchDeploymentTargetState.Succeeded, PatchTargetRestart.Restarted, null)]
    [InlineData(PatchDeploymentTargetState.Failed, null, null)]
    [InlineData(PatchDeploymentTargetState.Unknown, null, FeatureUpdateRules.OrdinaryOpenMessage)]
    [InlineData(PatchDeploymentTargetState.Succeeded, PatchTargetRestart.Required, FeatureUpdateRules.RestartFirstMessage)]
    public async Task A_new_version_of_Windows_waits_for_the_other_updates_of_the_round(PatchDeploymentTargetState ended, PatchTargetRestart? restart,
        string? answer)
    {
        var (_, policy, rounds) = await FeatureRoundAsync();
        Assert.NotNull((await PartOfRoundAsync(policy, feature: false))!.JobId);
        Assert.Null((await PartOfRoundAsync(policy, feature: true))!.JobId);
        await rounds.StartJobsAsync(CancellationToken.None);
        Assert.Null((await PartOfRoundAsync(policy, feature: true))!.JobId);

        await EndOrdinaryAsync(policy, ended, restart);
        await rounds.StartJobsAsync(CancellationToken.None);
        var target = (await PartOfRoundAsync(policy, feature: true))!;
        Assert.Equal((answer is null, answer), (target.JobId is not null, target.Message));
        Assert.Equal(answer is null ? PatchDeploymentTargetState.Pending : PatchDeploymentTargetState.Unknown, target.State);
    }

    [Fact]
    public async Task It_starts_at_once_with_nothing_else_to_install_and_only_where_the_policy_allows_it()
    {
        var (_, alone, _) = await FeatureRoundAsync(other: false);
        Assert.Equal(PatchRounds.NothingToInstallMessage, (await PartOfRoundAsync(alone, feature: false))!.Message);
        Assert.NotNull((await PartOfRoundAsync(alone, feature: true))!.JobId);

        var (_, off, _) = await FeatureRoundAsync(maxVersion: null);
        Assert.NotNull(await PartOfRoundAsync(off, feature: false));
        Assert.Null(await PartOfRoundAsync(off, feature: true));
    }

    [Fact]
    public async Task The_rounds_stop_after_three_attempts()
    {
        var (_, twice, _) = await FeatureRoundAsync(attempts: FeatureUpdateRules.MaxAttempts - 1);
        Assert.NotNull(await PartOfRoundAsync(twice, feature: true));
        var (_, stopped, _) = await FeatureRoundAsync(attempts: FeatureUpdateRules.MaxAttempts);
        Assert.Null(await PartOfRoundAsync(stopped, feature: true));
    }

    // --- A shutdown during the installation (PATCHING.md section 20) ---

    /// <summary>A round whose first job runs; the endpoint misses one update and was scanned before it.</summary>
    private async Task<(Endpoint Endpoint, PatchPolicy Policy, PatchRoundService Rounds)> RunningRoundAsync()
    {
        var (endpoint, policy) = await ScopeAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.EndpointPatchStates.Add(new EndpointPatchState
            {
                EndpointId = endpoint.Id, ClientId = endpoint.ClientId, Engine = PatchEngine.Fleeto, ProductLastSeenAt = _fixture.Now, UpdatedAt = _fixture.Now
            });
            db.EndpointMissingUpdates.Add(new EndpointMissingUpdate
            {
                Id = Guid.NewGuid(), EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ExternalUpdateId = "curl:amd64", Name = "curl",
                FirstSeenAt = _fixture.Now, UpdatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        var rounds = _fixture.PatchRounds();
        await rounds.StartRoundsAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(2));
        await rounds.StartRoundsAsync(CancellationToken.None);
        await rounds.StartJobsAsync(CancellationToken.None);
        return (endpoint, policy, rounds);
    }

    /// <summary>The gateway stored the end of the current job of the round, and the workers followed it.</summary>
    private async Task<PatchDeploymentTarget> EndJobAsync(PatchPolicy policy, JobState state, JobResult? result, JobInterruption? interruption = null)
    {
        var jobId = (await PartOfRoundAsync(policy, feature: false))!.JobId;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, state).SetProperty(j => j.Result, result)
                .SetProperty(j => j.Interruption, interruption).SetProperty(j => j.CompletedAt, result == null ? null : _fixture.Now)
                .SetProperty(j => j.Signature, new byte[64]).SetProperty(j => j.OutputState, JobOutputState.Complete));
        }

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);
        return (await PartOfRoundAsync(policy, feature: false))!;
    }

    private async Task<PatchDeploymentTarget> ScanAsync(Endpoint endpoint, PatchPolicy policy, PatchRoundService rounds, bool missing)
    {
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(5));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.EndpointPatchStates.Where(s => s.EndpointId == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ProductLastSeenAt, _fixture.Now));
            if (!missing)
            {
                await db.EndpointMissingUpdates.Where(u => u.EndpointId == endpoint.Id).ExecuteDeleteAsync();
            }
        }

        await rounds.StartSecondAttemptsAsync(CancellationToken.None);
        return (await PartOfRoundAsync(policy, feature: false))!;
    }

    private async Task<List<Job>> JobsOfAsync(Guid targetId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Jobs.AsNoTracking().Where(j => j.PatchDeploymentTargetId == targetId).OrderBy(j => j.PatchAttempt).ToListAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_round_that_a_restart_interrupted_is_tried_once_more_after_the_next_scan(bool interruptedAgain)
    {
        var (endpoint, policy, rounds) = await RunningRoundAsync();
        var waiting = await EndJobAsync(policy, JobState.Lost, JobResult.Interrupted, JobInterruption.EndpointRestarted);
        Assert.Equal((PatchDeploymentTargetState.Pending, PatchRounds.InterruptedWaitsMessage), (waiting.State, waiting.Message));
        Assert.NotNull(waiting.InterruptedAt);

        // The scan from before the interruption does not count, and following again changes nothing.
        await rounds.StartJobsAsync(CancellationToken.None);
        await rounds.StartSecondAttemptsAsync(CancellationToken.None);
        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);
        var first = Assert.Single(await JobsOfAsync(waiting.Id));

        var started = await ScanAsync(endpoint, policy, rounds, missing: true);
        await rounds.StartSecondAttemptsAsync(CancellationToken.None);
        var jobs = await JobsOfAsync(waiting.Id);
        Assert.Equal([1, 2], jobs.Select(j => j.PatchAttempt));
        Assert.Equal((jobs[1].Id, first.ValidUntil, PatchRounds.AutomaticInitiator), (started.JobId, jobs[1].ValidUntil, jobs[1].InitiatedByUserId));
        Assert.Equal(PatchRounds.SecondAttemptMessage, started.Message);

        var ended = interruptedAgain
            ? await EndJobAsync(policy, JobState.Lost, JobResult.Interrupted, JobInterruption.EndpointRestarted)
            : await EndJobAsync(policy, JobState.Succeeded, JobResult.Exited);
        Assert.Equal(interruptedAgain
            ? (PatchDeploymentTargetState.Unknown, PatchRounds.InterruptedAgainMessage)
            : (PatchDeploymentTargetState.Succeeded, PatchRounds.SecondAttemptDoneMessage), (ended.State, ended.Message));
        await ScanAsync(endpoint, policy, rounds, missing: true);
        Assert.Equal(2, (await JobsOfAsync(waiting.Id)).Count);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(interruptedAgain ? 2 : 1, await db.PatchDeploymentSteps.CountAsync(s => s.TargetId == waiting.Id && s.Status == "Interrupted"));
    }

    [Fact]
    public async Task A_scan_that_finds_nothing_left_ends_the_round_well_without_a_second_job()
    {
        var (endpoint, policy, rounds) = await RunningRoundAsync();
        await EndJobAsync(policy, JobState.Lost, JobResult.Interrupted, JobInterruption.EndpointRestarted);
        var target = await ScanAsync(endpoint, policy, rounds, missing: false);
        Assert.Equal((PatchDeploymentTargetState.Succeeded, PatchRounds.InterruptedNothingLeftMessage), (target.State, target.Message));
        Assert.Single(await JobsOfAsync(target.Id));
    }

    [Fact]
    public async Task A_laptop_that_reports_after_its_job_was_given_up_still_gets_its_second_attempt_but_not_after_the_window()
    {
        var (_, policy, rounds) = await RunningRoundAsync();
        var silent = await EndJobAsync(policy, JobState.Lost, null);
        Assert.Equal((PatchDeploymentTargetState.Running, PatchRounds.NoReportYetMessage), (silent.State, silent.Message));
        Assert.Equal(PatchDeploymentTargetState.Pending,
            (await EndJobAsync(policy, JobState.Lost, JobResult.Interrupted, JobInterruption.EndpointRestarted)).State);

        _fixture.Db.Time.Advance(TimeSpan.FromHours(6));
        await rounds.StartSecondAttemptsAsync(CancellationToken.None);
        var late = (await PartOfRoundAsync(policy, feature: false))!;
        Assert.Equal((PatchDeploymentTargetState.Unknown, PatchRounds.InterruptedExpiredMessage), (late.State, late.Message));

        var (_, gone, _) = await RunningRoundAsync();
        await EndJobAsync(gone, JobState.Lost, null);
        _fixture.Db.Time.Advance(TimeSpan.FromHours(6));
        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);
        Assert.Equal(PatchDeploymentTargetState.Unknown, (await PartOfRoundAsync(gone, feature: false))!.State);
    }

    [Fact]
    public async Task A_stop_of_the_agent_alone_gives_no_second_attempt_and_the_database_refuses_one()
    {
        var (endpoint, policy, rounds) = await RunningRoundAsync();
        var target = await EndJobAsync(policy, JobState.Lost, JobResult.Interrupted, JobInterruption.AgentStopped);
        Assert.Equal(PatchDeploymentTargetState.Unknown, target.State);
        await ScanAsync(endpoint, policy, rounds, missing: true);
        var first = Assert.Single(await JobsOfAsync(target.Id));

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.Jobs.Add(new Job
        {
            Id = Guid.NewGuid(), ClientId = first.ClientId, EndpointId = first.EndpointId, BatchId = first.BatchId, Type = JobType.PatchInstall,
            ScriptName = first.ScriptName, CreatedAt = _fixture.Now, ValidUntil = _fixture.Now.AddHours(1), InitiatedByUserId = PatchRounds.AutomaticInitiator,
            InitiatedByName = "Fleeto", PatchDeploymentId = first.PatchDeploymentId, PatchDeploymentTargetId = target.Id, PatchAttempt = 2
        });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("42501", Assert.IsType<PostgresException>(error.InnerException).SqlState);
        // The attempt is frozen, and the workers cannot write what interrupted a job.
        var frozen = await Assert.ThrowsAsync<PostgresException>(() => db.Jobs.Where(j => j.Id == first.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.PatchAttempt, 2)));
        Assert.Equal("42501", frozen.SqlState);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE fleeto_workers");
        var claimed = await Assert.ThrowsAsync<PostgresException>(() => db.Jobs.Where(j => j.Id == first.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Interruption, JobInterruption.EndpointRestarted)));
        Assert.Equal("42501", claimed.SqlState);
    }
}
