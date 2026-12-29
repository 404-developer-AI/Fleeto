using Fleeto.Core.Entities;
using Fleeto.Workers.Checks;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Guarantees that retention deletes only data that is out of retention, including every check result of a deleted
/// endpoint and its evaluation cursor, and keeps everything that is still within its period.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class RetentionTests
{
    private readonly WorkersFixture _fixture;

    public RetentionTests(WorkersFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<List<DateTime>> SignalMinutesAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.SecuritySignals.AsNoTracking().Select(s => s.Minute).Distinct().OrderBy(m => m).ToListAsync();
    }

    [Fact]
    public async Task Security_signals_are_kept_for_30_days()
    {
        var now = _fixture.Now;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.SecuritySignals.ExecuteDeleteAsync();
            db.SecuritySignals.AddRange(new[] { 29, 31 }.Select(days => new SecuritySignal
            {
                Minute = now.AddDays(-days), Component = "web", Kind = SecuritySignalKind.NotFound, Network = "81.2.69.1/32", Count = 1
            }));
            await db.SaveChangesAsync();
        }

        await _fixture.Retention().RunAsync(CancellationToken.None);

        Assert.InRange(now - Assert.Single(await SignalMinutesAsync()), TimeSpan.FromDays(28.9), TimeSpan.FromDays(29.1));
    }

    [Fact]
    public async Task Security_signals_above_their_number_go_oldest_first()
    {
        var now = _fixture.Now;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.SecuritySignals.ExecuteDeleteAsync();
            db.SecuritySignals.AddRange(Enumerable.Range(1, 5).SelectMany(hours => Enumerable.Range(1, 2).Select(n => new SecuritySignal
            {
                Minute = now.AddHours(-hours), Component = "web", Kind = SecuritySignalKind.NotFound, Network = $"81.2.69.{n}/32", Count = 1
            })));
            await db.SaveChangesAsync();
        }

        await _fixture.Retention(maxSecuritySignals: 4).RunAsync(CancellationToken.None);

        var kept = await SignalMinutesAsync();
        Assert.Equal(2, kept.Count);
        Assert.InRange(now - kept[0], TimeSpan.FromHours(1.9), TimeSpan.FromHours(2.1));
    }

    [Fact]
    public async Task Retention_deletes_only_what_is_out_of_retention()
    {
        await _fixture.Db.LoadTestLicenseAsync(1000);
        var (client, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-KEEP");
        var away = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "WS-AWAY");
        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);
        var now = _fixture.Now;

        Guid oldResultEndpoint = endpoint.Id;
        var ids = new Dictionary<string, object>();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            CheckResult Result(DateTime time) => new()
            {
                Time = time, ClientId = client.Id, EndpointId = endpoint.Id, CheckDefinitionId = cpu.Id, AgentTime = time, Value = 1, ConfigVersion = 1
            };

            db.CheckResults.AddRange(Result(now.AddDays(-40)), Result(now.AddDays(-1)));
            db.IngestBatches.AddRange(
                new IngestBatch { EndpointId = endpoint.Id, ClientId = client.Id, Sequence = 1, ReceivedAt = now.AddDays(-8) },
                new IngestBatch { EndpointId = endpoint.Id, ClientId = client.Id, Sequence = 2, ReceivedAt = now.AddDays(-1) });

            SigningRequest Request(SigningRequestState state, DateTime created) => new()
            {
                Id = Guid.NewGuid(), ClientId = client.Id, Kind = SigningRequestKind.AgentConfig, SubjectId = endpoint.Id, RequestedBy = "workers",
                State = state, CreatedAt = created
            };

            var oldCompleted = Request(SigningRequestState.Completed, now.AddDays(-8));
            var oldPending = Request(SigningRequestState.Pending, now.AddDays(-8));
            var recentCompleted = Request(SigningRequestState.Completed, now.AddDays(-1));
            db.SigningRequests.AddRange(oldCompleted, oldPending, recentCompleted);
            ids["oldCompleted"] = oldCompleted.Id;
            ids["oldPending"] = oldPending.Id;
            ids["recentCompleted"] = recentCompleted.Id;

            db.EndpointEvents.AddRange(
                new EndpointEvent { ClientId = client.Id, EndpointId = endpoint.Id, Kind = EndpointEventKind.Connected, Detail = "old processed", Time = now.AddDays(-31), ProcessedAt = now.AddDays(-31) },
                new EndpointEvent { ClientId = client.Id, EndpointId = endpoint.Id, Kind = EndpointEventKind.Connected, Detail = "old unprocessed", Time = now.AddDays(-31) },
                new EndpointEvent { ClientId = client.Id, EndpointId = endpoint.Id, Kind = EndpointEventKind.Connected, Detail = "recent processed", Time = now.AddDays(-1), ProcessedAt = now });

            OutboxEmail Email(string tag, DateTime created, DateTime? sent, int attempts) => new()
            {
                Id = Guid.NewGuid(), ToAddress = $"{tag}-{endpoint.Id:N}@test.example", Subject = tag, Category = "test", CreatedAt = created,
                NextAttemptAt = created, SentAt = sent, Attempts = attempts
            };

            db.OutboxEmails.AddRange(
                Email("sent-old", now.AddDays(-31), now.AddDays(-31), 1),
                Email("sent-recent", now.AddDays(-1), now.AddDays(-1), 1),
                Email("failed-old", now.AddDays(-91), null, 10),
                Email("failed-recent", now.AddDays(-31), null, 10),
                Email("pending-old", now.AddDays(-91), null, 3));

            AgentCertificate Certificate(string tag, DateTime expires) => new()
            {
                Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, Fingerprint = (tag + Guid.NewGuid().ToString("N")).PadRight(64, '0')[..64],
                PublicKeyFingerprint = new string('a', 64), SerialNumber = tag, IssuedAt = expires.AddDays(-90), ExpiresAt = expires
            };

            db.AgentCertificates.AddRange(Certificate("expired-old", now.AddDays(-31)), Certificate("expired-recent", now.AddDays(-1)));

            // An agent that was off: its newest certificate is kept for as long as the agent may get a new one with it, per service.
            AgentCertificate OfOther(string tag, DateTime expires, AgentComponent role)
            {
                var certificate = Certificate(tag, expires);
                (certificate.EndpointId, certificate.Role) = (away.Id, role);
                return certificate;
            }

            db.AgentCertificates.AddRange(
                OfOther("away-older", now.AddDays(-200), AgentComponent.Agent), OfOther("away-newest", now.AddDays(-120), AgentComponent.Agent),
                OfOther("away-watchdog", now.AddDays(-366), AgentComponent.Watchdog));

            MaintenanceRecord Maintenance(string reason, DateTime started, DateTime? endsAt, DateTime? endedAt) => new()
            {
                ClientId = client.Id, EndpointId = endpoint.Id, StartedAt = started, EndsAt = endsAt, EndedAt = endedAt, Reason = reason
            };

            db.MaintenanceRecords.AddRange(
                Maintenance("ran out long ago", now.AddDays(-402), now.AddDays(-401), null),
                Maintenance("ended by hand long ago", now.AddDays(-500), null, now.AddDays(-401)),
                Maintenance("ended within the year", now.AddDays(-402), null, now.AddDays(-399)),
                Maintenance("still running", now.AddDays(-500), null, null));

            EnrollmentToken Token(string tag, DateTime expires, int? maxUses, int useCount, DateTime created) => new()
            {
                Id = Guid.NewGuid(), ClientId = client.Id, SiteId = site.Id, Name = tag, TokenHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..32],
                ExpiresAt = expires, MaxUses = maxUses, UseCount = useCount, CreatedAt = created
            };

            db.EnrollmentTokens.AddRange(
                Token("expired-old", now.AddDays(-31), 1, 0, now.AddDays(-40)),
                Token("used-old", now.AddDays(10), 1, 1, now.AddDays(-40)),
                Token("valid", now.AddDays(10), 1, 0, now.AddDays(-40)),
                Token("used-recent", now.AddDays(10), 1, 1, now.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        // A deleted endpoint with evaluated results of all ages.
        var gone = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-GONE");
        await _fixture.InsertResultAsync(gone, cpu, 50);
        await _fixture.CheckEvaluation().EvaluateEndpointAsync(gone.Id, CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.CheckResults.Add(new CheckResult
            {
                Time = now.AddDays(-10), ClientId = client.Id, EndpointId = gone.Id, CheckDefinitionId = cpu.Id, AgentTime = now, Value = 1, ConfigVersion = 1
            });
            await db.SaveChangesAsync();
            await db.Endpoints.Where(e => e.Id == gone.Id).ExecuteDeleteAsync();
        }

        await _fixture.Retention().RunAsync(CancellationToken.None);

        await using var check = _fixture.Db.DbFactory.CreateSystem();
        // With TimescaleDB its retention policy removes old chunks, so the service leaves results by age alone.
        var timescale = await check.Database.SqlQueryRaw<bool>("""SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'timescaledb') AS "Value" """).SingleAsync();
        var results = await check.CheckResults.AsNoTracking().Where(r => r.EndpointId == oldResultEndpoint).OrderBy(r => r.Time).ToListAsync();
        Assert.Equal(timescale ? 2 : 1, results.Count);
        Assert.True(results[^1].Time > now.AddDays(-2));
        Assert.False(await check.CheckResults.AnyAsync(r => r.EndpointId == gone.Id));
        Assert.False(await check.WorkerWatermarks.AnyAsync(w => w.Name == CheckEvaluationService.WatermarkName(gone.Id)));

        Assert.Equal([2L], await check.IngestBatches.Where(b => b.EndpointId == endpoint.Id).Select(b => b.Sequence).ToListAsync());

        var requests = await check.SigningRequests.Where(r => r.SubjectId == endpoint.Id).Select(r => r.Id).ToListAsync();
        Assert.DoesNotContain((Guid)ids["oldCompleted"], requests);
        Assert.Contains((Guid)ids["oldPending"], requests);
        Assert.Contains((Guid)ids["recentCompleted"], requests);

        Assert.Equal(["old unprocessed", "recent processed"],
            (await check.EndpointEvents.Where(e => e.EndpointId == endpoint.Id).Select(e => e.Detail).ToListAsync()).Order().ToArray());

        var emails = await check.OutboxEmails.Where(e => e.ToAddress.EndsWith($"-{endpoint.Id:N}@test.example")).Select(e => e.Subject).ToListAsync();
        Assert.Equal(["failed-recent", "pending-old", "sent-recent"], emails.Order().ToArray());

        Assert.Equal(["ended within the year", "still running"],
            (await check.MaintenanceRecords.Where(m => m.EndpointId == endpoint.Id).Select(m => m.Reason!).ToListAsync()).Order().ToArray());

        Assert.Equal(["away-newest"], await check.AgentCertificates.Where(c => c.EndpointId == away.Id).Select(c => c.SerialNumber).ToListAsync());
        Assert.Equal(["expired-recent"], await check.AgentCertificates.Where(c => c.EndpointId == endpoint.Id).Select(c => c.SerialNumber).ToListAsync());
        Assert.Equal(["used-recent", "valid"], (await check.EnrollmentTokens.Where(t => t.SiteId == site.Id).Select(t => t.Name).ToListAsync()).Order().ToArray());
    }

    private const string SetDecompressionLimitSql = """
        DO $$ BEGIN
          EXECUTE format('ALTER DATABASE %I SET timescaledb.max_tuples_decompressed_per_dml_transaction = 10', current_database());
        END $$
        """;

    private const string ResetDecompressionLimitSql = """
        DO $$ BEGIN
          EXECUTE format('ALTER DATABASE %I RESET timescaledb.max_tuples_decompressed_per_dml_transaction', current_database());
        END $$
        """;

    /// <summary>
    /// Found on the first VPS (2026-12-04): every run failed with "tuple decompression limit exceeded", because the deletes of
    /// check results reached the compressed chunks of other endpoints, and nothing after them ran. The limit is lowered here so a
    /// handful of rows shows what 100,000 rows did there.
    /// </summary>
    [Fact]
    public async Task Retention_purges_a_deleted_endpoint_from_compressed_check_results_without_decompressing_the_others()
    {
        await using (var probe = _fixture.Db.DbFactory.CreateSystem())
        {
            if (!await probe.Database.SqlQueryRaw<bool>("""SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'timescaledb') AS "Value" """).SingleAsync())
            {
                return; // Without TimescaleDB nothing is compressed; the test above covers plain deletes.
            }
        }

        await _fixture.Db.LoadTestLicenseAsync(1000);
        var (client, site) = await _fixture.CreateClientAndSiteAsync();
        var keep = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-COMPRESSED-KEEP");
        var gone = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-COMPRESSED-GONE");
        var cpu = await _fixture.CreateCheckAsync(site, CheckType.CpuUsage, 80, 90);
        var now = _fixture.Now;

        await _fixture.InsertResultAsync(gone, cpu, 50);
        await _fixture.CheckEvaluation().EvaluateEndpointAsync(gone.Id, CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var endpoint in new[] { keep, gone })
            {
                for (var i = 0; i < 50; i++)
                {
                    var time = now.AddDays(-10).AddMinutes(i);
                    db.CheckResults.Add(new CheckResult
                    {
                        Time = time, ClientId = client.Id, EndpointId = endpoint.Id, CheckDefinitionId = cpu.Id, AgentTime = time, Value = i, ConfigVersion = 1
                    });
                }
            }

            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""SELECT compress_chunk(c, true) FROM show_chunks('"CheckResults"', older_than => @cutoff) c""",
                new Npgsql.NpgsqlParameter("cutoff", now.AddDays(-3)));
            await db.Endpoints.Where(e => e.Id == gone.Id).ExecuteDeleteAsync();
            await db.Database.ExecuteSqlRawAsync(SetDecompressionLimitSql);
        }

        _fixture.Db.DataSource.Clear();
        try
        {
            var deleted = await _fixture.Retention().RunAsync(CancellationToken.None);
            Assert.True(deleted["CheckResults (deleted endpoints)"] >= 51);
        }
        finally
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.Database.ExecuteSqlRawAsync(ResetDecompressionLimitSql);
            _fixture.Db.DataSource.Clear();
        }

        await using var check = _fixture.Db.DbFactory.CreateSystem();
        Assert.False(await check.CheckResults.AnyAsync(r => r.EndpointId == gone.Id));
        Assert.Equal(50, await check.CheckResults.CountAsync(r => r.EndpointId == keep.Id));
        Assert.False(await check.WorkerWatermarks.AnyAsync(w => w.Name == CheckEvaluationService.WatermarkName(gone.Id)));
    }

    [Fact]
    public async Task Resolved_alerts_go_after_their_months_and_an_open_one_never()
    {
        await _fixture.Db.LoadTestLicenseAsync(1000);
        var (client, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-ALERTS");
        var now = _fixture.Now;
        Alert Of(string title, AlertState state, int openedMonths, int resolvedMonths) => new()
        {
            Id = Guid.NewGuid(), ClientId = client.Id, EndpointId = endpoint.Id, Kind = AlertKind.Check, Severity = AlertSeverity.Warning, Title = title,
            State = state, OpenedAt = now.AddMonths(-openedMonths), UpdatedAt = now, ResolvedAt = state == AlertState.Resolved ? now.AddMonths(-resolvedMonths) : null
        };
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.Alerts.AddRange(Of("old", AlertState.Resolved, 20, 14), Of("recent", AlertState.Resolved, 20, 3), Of("open", AlertState.Open, 40, 0),
                Of("acknowledged", AlertState.Acknowledged, 40, 0));
            await db.SaveChangesAsync();
        }

        async Task<List<string>> TitlesAsync()
        {
            await _fixture.Retention().RunAsync(CancellationToken.None);
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            return await db.Alerts.Where(a => a.EndpointId == endpoint.Id).Select(a => a.Title).Order().ToListAsync();
        }

        Assert.Equal(["acknowledged", "open", "recent"], await TitlesAsync());
        await _fixture.Settings().SetStringAsync(Infrastructure.Settings.SettingKeys.RetentionResolvedAlertsMonths, "2", false, null);
        Assert.Equal(["acknowledged", "open"], await TitlesAsync());
        await _fixture.Settings().SetStringAsync(Infrastructure.Settings.SettingKeys.RetentionResolvedAlertsMonths, "13", false, null);
    }
}
