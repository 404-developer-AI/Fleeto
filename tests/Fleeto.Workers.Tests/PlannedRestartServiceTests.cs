using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Workers.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Planned restarts (0.9.0), with the grants and triggers of the workers role: a restart starts once at its time, waits for an
/// installation of updates, is never made up for later, and follows its job to the end.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class PlannedRestartServiceTests : IAsyncLifetime
{
    private readonly WorkersFixture _fixture;
    private Npgsql.NpgsqlDataSource _source = null!;
    private PlannedRestartService _service = null!;

    /// <summary>A clock of its own at the real time: the database compares with now(), and other tests move the clock of the fixture ahead.</summary>
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public PlannedRestartServiceTests(WorkersFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _source = await _fixture.WorkersRoleAsync();
        _service = new PlannedRestartService(new FleetoDbContextFactory(FleetoDbContextFactory.BuildOptions(_source)), _fixture.Db.Bus,
            _fixture.Heartbeat(), _time, NullLogger<PlannedRestartService>.Instance);
    }

    public async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<EndpointRestart> PlanAsync(TimeSpan dueAgo)
    {
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-PLANNED");
        var restart = new EndpointRestart
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, DueAt = Now - dueAgo,
            RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tess Tech", RequestedAt = Now.AddDays(-1)
        };
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.EndpointRestarts.Add(restart);
        await db.SaveChangesAsync();
        return restart;
    }

    private async Task<EndpointRestart> ReadAsync(EndpointRestart restart)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.EndpointRestarts.AsNoTracking().SingleAsync(r => r.Id == restart.Id);
    }

    private async Task EndJobAsync(EndpointRestart restart, JobState state, string? error = null)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Jobs.Where(j => j.EndpointId == restart.EndpointId && j.Type == JobType.Restart)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, state).SetProperty(j => j.Error, error)
                .SetProperty(j => j.Payload, new byte[] { 1 }).SetProperty(j => j.Signature, new byte[64]));
    }

    [Fact]
    public async Task A_planned_restart_starts_once_at_its_time_and_closes_when_the_endpoint_restarted()
    {
        var early = await PlanAsync(TimeSpan.FromMinutes(-5));
        var restart = await PlanAsync(TimeSpan.FromMinutes(1));

        await _service.ProcessAsync(CancellationToken.None);
        await _service.ProcessAsync(CancellationToken.None);

        Assert.Equal(EndpointRestartState.Planned, (await ReadAsync(early)).State);
        var started = await ReadAsync(restart);
        Assert.Equal(EndpointRestartState.Started, started.State);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.EndpointId == restart.EndpointId);
            Assert.Equal((started.JobId!.Value, JobType.Restart, Guid.Empty), (job.Id, job.Type, job.InitiatedByUserId));
            Assert.Equal(started.DueAt + RestartRules.PlannedWindow, job.ValidUntil);
            Assert.True(await db.SigningRequests.AnyAsync(r => r.SubjectId == job.Id));
        }

        await EndJobAsync(restart, JobState.Succeeded);
        await _service.ProcessAsync(CancellationToken.None);
        var done = await ReadAsync(restart);
        Assert.Equal(EndpointRestartState.Completed, done.State);
        Assert.NotNull(done.ClosedAt);
    }

    [Theory]
    [InlineData(JobState.Expired, null, PlannedRestartService.OfflineReason)]
    [InlineData(JobState.Failed, "The endpoint could not be restarted.", "The endpoint could not be restarted.")]
    [InlineData(JobState.Lost, null, PlannedRestartService.UnknownReason)]
    [InlineData(JobState.Cancelled, "The endpoint enrolled again.", "The endpoint enrolled again.")]
    public async Task A_restart_that_did_not_happen_stays_visible_with_its_reason(JobState state, string? error, string reason)
    {
        var restart = await PlanAsync(TimeSpan.FromMinutes(1));
        await _service.ProcessAsync(CancellationToken.None);
        await EndJobAsync(restart, state, error);

        await _service.ProcessAsync(CancellationToken.None);

        var failed = await ReadAsync(restart);
        Assert.Equal((EndpointRestartState.Failed, reason, (DateTime?)null), (failed.State, failed.Reason!, failed.ClosedAt));
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.EndpointRestartFailed && a.TargetId == restart.EndpointId.ToString()));
    }

    [Fact]
    public async Task A_restart_waits_for_an_installation_of_updates_and_is_not_made_up_for_after_its_window()
    {
        var waiting = await PlanAsync(TimeSpan.FromMinutes(1));
        var missed = await PlanAsync(RestartRules.PlannedWindow + TimeSpan.FromMinutes(1));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // Without its triggers: an installation job otherwise needs a whole deployment, which this test is not about.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
            db.Jobs.Add(new Job
            {
                Id = Guid.NewGuid(), ClientId = waiting.ClientId, EndpointId = waiting.EndpointId, BatchId = Guid.NewGuid(), Type = JobType.PatchInstall,
                ScriptName = "Install updates", TimeoutSeconds = 3600, MaxOutputBytes = 1024, CreatedAt = Now, ValidUntil = Now.AddHours(1),
                InitiatedByUserId = Guid.NewGuid(), InitiatedByName = "Tess Tech", State = JobState.Running, StartedAt = Now,
                Payload = [1], Signature = new byte[64]
            });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await _service.ProcessAsync(CancellationToken.None);

        Assert.Equal(EndpointRestartState.Planned, (await ReadAsync(waiting)).State);
        var late = await ReadAsync(missed);
        Assert.Equal((EndpointRestartState.Failed, PlannedRestartService.TooLateReason), (late.State, late.Reason!));
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.False(await read.Jobs.AnyAsync(j => j.Type == JobType.Restart && (j.EndpointId == waiting.EndpointId || j.EndpointId == missed.EndpointId)));
    }
}
