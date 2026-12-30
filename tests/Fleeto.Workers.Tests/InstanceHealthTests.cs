using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Workers.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Instance health in the workers (0.6.0): a sample is stored, a problem opens an issue, a worse one escalates it and one that
/// stays away 15 minutes resolves it, and only the channels an admin chose for instance health are told. The /proc parsers read
/// what Linux writes.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class InstanceHealthTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private readonly WorkersFixture _fixture;

    public InstanceHealthTests(WorkersFixture fixture) => _fixture = fixture;

    private InstanceHealthService Service() =>
        new(_fixture.Db.DbFactory, _fixture.Settings(), new HostMetricsReader(), _fixture.Clock(), _fixture.Heartbeat(), _fixture.Db.Bus, _fixture.Db.Time,
            NullLogger<InstanceHealthService>.Instance);

    private static HostHealth Disk(long totalGb, long freeGb) => HostHealth.Unknown with { DiskTotalBytes = totalGb * Gb, DiskFreeBytes = freeGb * Gb };

    [Fact]
    public async Task A_disk_problem_opens_escalates_and_resolves_and_reaches_only_instance_health_channels()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var health = $"health-{suffix}@example.com";
        var other = $"other-{suffix}@example.com";
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.InstanceHealthIssues.ExecuteDeleteAsync();
            var now = _fixture.Now;
            db.NotificationChannels.Add(new NotificationChannel
            {
                Id = Guid.NewGuid(), Name = "Health " + suffix, Recipients = health, InstanceHealth = true, CreatedAt = now, UpdatedAt = now
            });
            db.NotificationChannels.Add(new NotificationChannel { Id = Guid.NewGuid(), Name = "Alerts " + suffix, Recipients = other, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        var service = Service();
        var findings = await service.SampleAsync(Disk(100, 15), CancellationToken.None);
        Assert.Contains(findings, f => f is { Key: "disk", Severity: AlertSeverity.Warning });

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var issue = await db.InstanceHealthIssues.SingleAsync(i => i.Key == "disk" && i.ResolvedAt == null);
            Assert.Equal((HealthComponent.Disk, AlertSeverity.Warning), (issue.Component, issue.Severity));
            Assert.StartsWith("The disk of the VPS is 85% full (15 GB free).", issue.Title);
            Assert.Equal(1, await db.OutboxEmails.CountAsync(e => e.ToAddress == health && e.Category == InstanceHealthService.CategoryOpened && e.Subject.Contains("disk")));
            Assert.Equal(0, await db.OutboxEmails.CountAsync(e => e.ToAddress == other));
            Assert.Single(await db.InstanceHealthSamples.Where(s => s.DiskFreeBytes == 15 * Gb).ToListAsync());
        }

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(5));
        await service.SampleAsync(Disk(100, 5), CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(AlertSeverity.Critical, (await db.InstanceHealthIssues.SingleAsync(i => i.Key == "disk" && i.ResolvedAt == null)).Severity);
            Assert.Equal(1, await db.OutboxEmails.CountAsync(e => e.ToAddress == health && e.Category == InstanceHealthService.CategoryEscalated));
        }

        // A healthy value does not resolve at once, so a disk around a threshold does not flap.
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(5));
        await service.SampleAsync(Disk(100, 60), CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.True(await db.InstanceHealthIssues.AnyAsync(i => i.Key == "disk" && i.ResolvedAt == null));
        }

        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(11));
        await service.SampleAsync(Disk(100, 60), CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.False(await db.InstanceHealthIssues.AnyAsync(i => i.Key == "disk" && i.ResolvedAt == null));
            Assert.Equal(1, await db.OutboxEmails.CountAsync(e => e.ToAddress == health && e.Category == InstanceHealthService.CategoryResolved));
            Assert.Equal(0, await db.OutboxEmails.CountAsync(e => e.ToAddress == other));
        }
    }

    [Fact]
    public async Task Database_values_and_query_statistics_are_read_without_failing()
    {
        var service = Service();
        await service.SampleAsync(HostHealth.Unknown, CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var sample = await db.InstanceHealthSamples.OrderByDescending(s => s.Id).FirstAsync();
            Assert.True(sample.DatabaseBytes > 0);
            Assert.True(sample.DatabaseMaxConnections > 0);
            // The largest tables, largest first. Which ones they are depends on the tables of the empty test database, not on a name.
            var tables = InstanceHealthRules.ParseDetail(sample.DetailJson).Tables;
            Assert.Equal(15, tables.Count);
            Assert.Equal(tables.OrderByDescending(t => t.Bytes).Select(t => t.Bytes), tables.Select(t => t.Bytes));
        }

        // Without the extension (local and CI databases) the reason is stored instead of statements.
        var statistics = await service.ReadQueryStatisticsAsync(CancellationToken.None);
        Assert.True(statistics.Problem is not null || statistics.Queries.Count > 0);
        Assert.NotNull(await _fixture.Settings().GetAsync<QueryStatistics>(Infrastructure.Settings.SettingKeys.InstanceHealthQueries));
    }

    [Fact]
    public void The_proc_parsers_read_what_linux_writes()
    {
        var memory = HostMetricsReader.ParseMeminfo("MemTotal:        8023456 kB\nMemFree:          123456 kB\nMemAvailable:    2000000 kB\nSwapTotal:       1048572 kB\nSwapFree:         524286 kB\n");
        Assert.Equal(new HostMetricsReader.Memory(8023456L * 1024, 2000000L * 1024, 1048572L * 1024, 524286L * 1024), memory);
        Assert.Null(HostMetricsReader.ParseMeminfo("garbage"));

        var before = HostMetricsReader.ParseCpu("cpu  100 0 100 700 100 0 0 0 0 0\ncpu0 1 2 3 4\n")!.Value;
        var after = HostMetricsReader.ParseCpu("cpu  250 0 150 750 150 0 0 0 0 0\n")!.Value;
        Assert.Equal(66.7, HostMetricsReader.CpuPercent(before, after));
        Assert.Null(HostMetricsReader.CpuPercent(after, after));
        Assert.Null(HostMetricsReader.ParseCpu("intr 1 2 3"));

        Assert.Equal(0.42, HostMetricsReader.ParseLoad1("0.42 0.50 0.61 1/345 6789\n"));
    }

    [Fact]
    public async Task Notifications_that_were_given_up_are_a_problem_for_a_day_without_naming_an_address()
    {
        await _fixture.ClearOutboxAsync();
        var channel = Guid.NewGuid();
        var off = Guid.NewGuid();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.OutboxWebhooks.ExecuteDeleteAsync();
            var now = _fixture.Now;
            foreach (var (id, enabled) in new[] { (channel, true), (off, false) })
            {
                db.NotificationChannels.Add(new NotificationChannel
                {
                    Id = id, Name = $"Lost {id:N}", Type = NotificationChannelType.Webhook, WebhookFormat = WebhookFormat.Generic, Enabled = enabled,
                    WebhookHost = "hooks.example.com", EncryptedWebhook = "x",
                    CreatedAt = now, UpdatedAt = now
                });
                db.OutboxWebhooks.Add(new OutboxWebhook
                {
                    Id = Guid.NewGuid(), NotificationChannelId = id, Category = "alert.opened", Payload = "{}", CreatedAt = now,
                    Attempts = Webhooks.OutboxWebhookService.MaxAttempts, NextAttemptAt = Email.OutboxEmailService.GivenUpSince(now), LastError = "HTTP 404."
                });
            }

            OutboxEmail Lost(DateTime givenUp, string error) => new()
            {
                Id = Guid.NewGuid(), ToAddress = "ops@example.com", Category = "alert.opened", Subject = "s", CreatedAt = givenUp, LastError = error,
                Attempts = Email.OutboxEmailService.MaxAttempts, NextAttemptAt = Email.OutboxEmailService.GivenUpSince(givenUp)
            };
            db.OutboxEmails.AddRange(Lost(now.AddHours(-1), "550 <ops@example.com>\nrefused"), Lost(now.AddHours(-30), "older"));
            await db.SaveChangesAsync();
        }

        var service = Service();
        var findings = await service.SampleAsync(HostHealth.Unknown, CancellationToken.None);

        var email = Assert.Single(findings, f => f.Key == "notifications.email.lost");
        Assert.StartsWith("1 email was given up", email.Title);
        Assert.Contains("The last error: 550 <(address)> refused.", email.Detail);
        Assert.DoesNotContain("ops@example.com", email.Detail);
        Assert.StartsWith("1 webhook notification was given up", Assert.Single(findings, f => f.Key == "notifications.webhooks.lost").Title);

        _fixture.Db.Time.Advance(TimeSpan.FromHours(25));
        Assert.DoesNotContain(await service.SampleAsync(HostHealth.Unknown, CancellationToken.None), f => f.Key.EndsWith(".lost", StringComparison.Ordinal));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.OutboxWebhooks.ExecuteDeleteAsync();
            await db.NotificationChannels.Where(c => c.Id == channel || c.Id == off).ExecuteDeleteAsync();
        }

        await _fixture.ClearOutboxAsync();
    }
}
