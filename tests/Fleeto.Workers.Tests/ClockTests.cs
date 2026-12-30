using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Endpoints;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Fleeto.Workers.Tests;

/// <summary>
/// A clock of the VPS that is wrong for a while, and a loop that gets stuck (0.9.1): a step ahead of days deletes nothing and is not
/// recorded until the clock ran on for a day, a run that does not end is cancelled, and a process that cannot recover stops.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class ClockTests : IAsyncLifetime
{
    private readonly WorkersFixture _fixture;

    public ClockTests(WorkersFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => SetSeenAsync(_fixture.Now);

    /// <summary>The other tests share the database: their clock is right.</summary>
    public Task DisposeAsync() => SetSeenAsync(_fixture.Now);

    private async Task SetSeenAsync(DateTime at)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Settings.Where(s => s.Key == LicenseService.ClockSettingKey).ExecuteDeleteAsync();
        db.Settings.Add(new Setting { Key = LicenseService.ClockSettingKey, Value = at.ToString("O"), UpdatedAt = _fixture.Now });
        await db.SaveChangesAsync();
    }

    private async Task<DateTime?> SeenAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await LicenseService.LatestSeenAsync(db);
    }

    [Fact]
    public async Task A_clock_that_is_suddenly_days_later_is_believed_after_a_day()
    {
        var seen = _fixture.Now.AddDays(-30);
        await SetSeenAsync(seen);
        var guard = _fixture.Clock();
        var monitor = _fixture.LicenseMonitor();
        await _fixture.Db.LoadTestLicenseAsync(1000);

        Assert.False((await guard.CheckAsync(CancellationToken.None)).Trusted);
        await monitor.RunAsync(CancellationToken.None);
        Assert.Equal(seen, await SeenAsync());
        _fixture.Db.Time.Advance(TimeSpan.FromHours(23));
        Assert.False((await guard.CheckAsync(CancellationToken.None)).Trusted);

        _fixture.Db.Time.Advance(TimeSpan.FromHours(1));
        Assert.True((await guard.CheckAsync(CancellationToken.None)).Trusted);
        await monitor.RunAsync(CancellationToken.None);
        Assert.Equal(_fixture.Now, (await SeenAsync())!.Value, TimeSpan.FromSeconds(1));
        Assert.True((await _fixture.Clock().CheckAsync(CancellationToken.None)).Trusted);
    }

    [Fact]
    public async Task Nothing_is_removed_for_good_on_the_word_of_such_a_clock()
    {
        var (client, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.AgentOnly, "WS-CLOCK");
        var certificate = Guid.NewGuid();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.ApprovalState, EndpointApprovalState.Pending).SetProperty(e => e.EnrolledAt, _fixture.Now.AddDays(-20))
                .SetProperty(e => e.ApprovalNotifiedAt, _fixture.Now));
            db.AgentCertificates.Add(new AgentCertificate
            {
                Id = certificate, ClientId = client.Id, EndpointId = endpoint.Id, Fingerprint = Guid.NewGuid().ToString("N").PadRight(64, '0'),
                PublicKeyFingerprint = new string('b', 64), SerialNumber = "clock", IssuedAt = _fixture.Now.AddDays(-500), ExpiresAt = _fixture.Now.AddDays(-410)
            });
            await db.SaveChangesAsync();
        }

        await SetSeenAsync(_fixture.Now.AddDays(-30));
        Assert.Empty(await _fixture.Retention().RunAsync(CancellationToken.None));
        await PassAsync();
        await using var check = _fixture.Db.DbFactory.CreateSystem();
        Assert.True(await check.AgentCertificates.AnyAsync(c => c.Id == certificate));
        Assert.True(await check.Endpoints.AnyAsync(e => e.Id == endpoint.Id));

        await SetSeenAsync(_fixture.Now);
        await PassAsync();
        Assert.False(await check.Endpoints.AnyAsync(e => e.Id == endpoint.Id));

        Task PassAsync() => new EndpointApprovalLoop(_fixture.Db.DbFactory, new EndpointApprovalService(_fixture.Db.DbFactory, _fixture.Db.Bus, _fixture.Db.Time),
            _fixture.Clock(), _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<EndpointApprovalLoop>.Instance).RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Loading_a_valid_license_puts_a_recorded_time_in_the_future_right()
    {
        await SetSeenAsync(_fixture.Now.AddDays(400));
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(_fixture.Now.AddDays(400), await LicenseService.ResetFutureClockAsync(db, _fixture.Now, CancellationToken.None));
        await db.SaveChangesAsync();
        Assert.Equal(_fixture.Now, await SeenAsync());
        Assert.Null(await LicenseService.ResetFutureClockAsync(db, _fixture.Now, CancellationToken.None));
    }

    [Fact]
    public void A_finding_tells_of_a_clock_that_is_held_back_or_ran_ahead()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        Assert.Null(ClockRules.Finding(null, now, false));
        Assert.Null(ClockRules.Finding(now.AddDays(-1), now, false));
        Assert.Contains("30 days ahead", ClockRules.Finding(now.AddDays(-30), now, true)!.Title);
        Assert.Contains("40 days ahead", ClockRules.Finding(now.AddDays(40), now, false)!.Title);
    }

    [Fact]
    public async Task A_run_that_does_not_end_is_cancelled_and_the_loop_goes_on()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var loop = new StuckLoop(new WorkerHeartbeat(time), time);
        await loop.StartAsync(CancellationToken.None);
        await loop.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        time.Advance(TimeSpan.FromMinutes(5));

        // It backs off and runs again.
        var again = loop.Started.Reader.ReadAsync().AsTask();
        for (var i = 0; i < 400 && !again.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(again, Task.Delay(25));
        }

        Assert.True(again.IsCompletedSuccessfully);
        await loop.StopAsync(CancellationToken.None);
    }

    private sealed class StuckLoop(WorkerHeartbeat heartbeat, TimeProvider time) : WorkerLoop("stuck", heartbeat, time, NullLogger.Instance)
    {
        public System.Threading.Channels.Channel<bool> Started { get; } = System.Threading.Channels.Channel.CreateUnbounded<bool>();

        protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

        protected override TimeSpan FirstRunDelay => TimeSpan.Zero;

        protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
        {
            Started.Writer.TryWrite(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return false;
        }
    }

    [Fact]
    public void A_clock_that_first_ran_ahead_and_was_then_corrected_counts_as_set_back()
    {
        var clock = new SetClock();
        var heartbeat = new WorkerHeartbeat(clock);
        clock.Now = clock.Now.AddDays(40);
        heartbeat.Report("a");
        Assert.Null(heartbeat.ClockSetBack());
        clock.Now = clock.Now.AddDays(-40);
        Assert.Equal(TimeSpan.FromDays(40), heartbeat.ClockSetBack());
    }

    [Fact]
    public void A_deployment_that_started_while_the_clock_ran_ahead_is_not_followed_until_that_date()
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var deployment = new PatchDeployment { RequestedAt = now.AddHours(-1), StartedAt = now.AddDays(300), FollowUntil = now.AddDays(302) };
        Assert.True(Integrations.PatchDeploymentService.Expired(deployment, now));
        deployment.StartedAt = now.AddMinutes(-30);
        Assert.False(Integrations.PatchDeploymentService.Expired(deployment, now));
    }

    [Fact]
    public async Task Old_days_are_dropped_only_from_the_tables_that_hold_them()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Database.ExecuteSqlRawAsync("SELECT fleeto_drop_old_chunks('CheckResults', now() - interval '10 years')");
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync("SELECT fleeto_drop_old_chunks('AuditEntries', now())"));
    }

    [Fact]
    public async Task A_last_seen_in_the_future_never_keeps_an_endpoint_from_counting_as_offline()
    {
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "WS-AHEAD");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsOnline, false)
                .SetProperty(e => e.LastSeenAt, _fixture.Now.AddDays(100)).SetProperty(e => e.WatchdogLastSeenAt, _fixture.Now.AddDays(100))
                .SetProperty(e => e.UpdatedAt, _fixture.Now.AddHours(-3)));
        }

        var health = _fixture.EndpointHealth();
        Assert.True(await health.RepairLastSeenAsync(CancellationToken.None) >= 1);
        Assert.Equal(0, await health.RepairLastSeenAsync(CancellationToken.None));
        await using var check = _fixture.Db.DbFactory.CreateSystem();
        var stored = await check.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id);
        Assert.Equal(_fixture.Now.AddHours(-3), stored.LastSeenAt!.Value, TimeSpan.FromSeconds(1));
        Assert.Equal(stored.LastSeenAt, stored.WatchdogLastSeenAt);

        Assert.False(GatewayOutageRules.IsAlive(_fixture.Now.AddDays(1), _fixture.Now));
        Assert.True(GatewayOutageRules.IsAlive(_fixture.Now.AddSeconds(5), _fixture.Now));
    }

    /// <summary>A clock somebody sets, next to a monotonic one that goes on.</summary>
    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        public TimeSpan Elapsed { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public int Stops { get; private set; }
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => Stops++;
    }

    [Fact]
    public void The_process_stops_for_a_loop_that_stays_stuck_and_for_a_clock_set_back_but_not_for_one_set_ahead()
    {
        var exitCode = Environment.ExitCode;
        try
        {
            var clock = new SetClock();
            var heartbeat = new WorkerHeartbeat(clock);
            var lifetime = new Lifetime();
            var service = new HeartbeatFileService(heartbeat, lifetime, NullLogger<HeartbeatFileService>.Instance);

            clock.Now = clock.Now.AddDays(40);
            heartbeat.BeginRun("backup", TimeSpan.FromHours(6));
            Assert.Empty(heartbeat.StaleLoops());
            Assert.False(service.RestartIfNeeded());

            clock.Elapsed += TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1);
            clock.Now += clock.Elapsed;
            Assert.Equal(["backup"], heartbeat.StaleLoops());
            Assert.False(service.RestartIfNeeded());
            clock.Elapsed += TimeSpan.FromMinutes(10);
            clock.Now += TimeSpan.FromMinutes(10);
            Assert.True(service.RestartIfNeeded());

            heartbeat.EndRun("backup");
            clock.Now = clock.Now.AddDays(-41);
            Assert.True(service.RestartIfNeeded());
            Assert.Equal(2, lifetime.Stops);
        }
        finally
        {
            Environment.ExitCode = exitCode;
        }
    }
}
