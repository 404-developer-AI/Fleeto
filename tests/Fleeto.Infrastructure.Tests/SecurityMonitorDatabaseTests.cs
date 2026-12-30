using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// The security monitor against a real database (0.7.0): a minute of signals is written in one batch, a component writes only its
/// own signals, web writes only manual blocks and the gateway none, every change of the blocked or allowed addresses raises a
/// notification, and the list loads what is active from the tables.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SecurityMonitorDatabaseTests
{
    private readonly Testing.TestDatabase _db;

    public SecurityMonitorDatabaseTests(DatabaseFixture fixture) => _db = fixture.Database;

    private async Task ClearAsync()
    {
        await using var db = _db.DbFactory.CreateSystem();
        await db.SecuritySignals.ExecuteDeleteAsync();
        await db.IpBlocks.ExecuteDeleteAsync();
        await db.IpAllows.ExecuteDeleteAsync();
    }

    [Fact]
    public async Task A_minute_of_signals_is_written_in_one_batch()
    {
        await ClearAsync();
        var recorder = new SecuritySignalRecorder("web", _db.Time);
        for (var i = 0; i < 12; i++)
        {
            recorder.Record(SecuritySignalKind.ScannerPath, IPAddress.Parse("81.2.69.160"));
        }

        recorder.Record(SecuritySignalKind.ApiKeyInvalid, IPAddress.Parse("2a01:4f8:1:2::9"), "key-1");
        var flusher = new SecuritySignalFlusher(recorder, _db.DataSource, _db.Time, NullLogger<SecuritySignalFlusher>.Instance);
        await flusher.FlushAsync(_db.Time.GetUtcNow().UtcDateTime.AddMinutes(1), CancellationToken.None);

        await using var db = _db.DbFactory.CreateSystem();
        var rows = await db.SecuritySignals.AsNoTracking().OrderByDescending(s => s.Count).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal((SecuritySignalKind.ScannerPath, "81.2.69.160/32", 12, "web"), (rows[0].Kind, rows[0].Network, rows[0].Count, rows[0].Component));
        Assert.Equal((SecuritySignalKind.ApiKeyInvalid, "2a01:4f8:1:2::/64", "key-1"), (rows[1].Kind, rows[1].Network, rows[1].Subject));
        Assert.Empty(recorder.Current());
    }

    [Fact]
    public async Task Each_component_writes_only_what_it_may()
    {
        await EnsureRolesAsync();
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Execute(connection, DatabaseGrants.BuildSql());

        await Execute(connection, "SET LOCAL ROLE fleeto_gateway");
        await Execute(connection, InsertSignal("gateway"));
        await ExpectRefusedAsync(connection, InsertSignal("web"));
        await ExpectRefusedAsync(connection, InsertBlock("Manual"));
        await Execute(connection, """SELECT count(*) FROM "IpBlocks" """);
        await Execute(connection, """SELECT count(*) FROM "IpAllows" """);
        await ExpectRefusedAsync(connection, """SELECT count(*) FROM "SecuritySignals" """);
        // The networks users signed in from, for the blocklist exemption, but never who signed in.
        await Execute(connection, """SELECT DISTINCT "Network" FROM "UserSignInNetworks" WHERE "LastSeen" >= now() - interval '30 days'""");
        await ExpectRefusedAsync(connection, """SELECT "UserId" FROM "UserSignInNetworks" """);

        await Execute(connection, "RESET ROLE");
        await Execute(connection, "SET LOCAL ROLE fleeto_web");
        await Execute(connection, InsertBlock("Manual"));
        await ExpectRefusedAsync(connection, InsertBlock("Automatic", "81.2.69.1/32"));
        await Execute(connection, """INSERT INTO "IpAllows" ("Id", "Network", "Description", "CreatedAt", "CreatedByName") VALUES (gen_random_uuid(), '81.2.69.2/32', 'office', now(), 'test')""");

        await Execute(connection, "RESET ROLE");
        await Execute(connection, "SET LOCAL ROLE fleeto_workers");
        await Execute(connection, InsertBlock("Automatic", "81.2.69.3/32"));
        await ExpectRefusedAsync(connection, InsertSignal("workers"));
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task A_change_of_the_blocked_or_allowed_addresses_raises_a_notification()
    {
        await ClearAsync();
        await using var listener = await _db.DataSource.OpenConnectionAsync();
        var received = new List<string>();
        listener.Notification += (_, e) => received.Add(e.Channel);
        await Execute(listener, "LISTEN fleeto_ip_blocks");

        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.IpBlocks.Add(new IpBlock { Id = Guid.NewGuid(), Network = "81.2.69.9/32", Reason = "test", CreatedAt = DateTime.UtcNow, CreatedByName = "test" });
            await db.SaveChangesAsync();
            db.IpAllows.Add(new IpAllow { Id = Guid.NewGuid(), Network = "81.2.69.10/32", Description = "test", CreatedAt = DateTime.UtcNow, CreatedByName = "test" });
            await db.SaveChangesAsync();
        }

        while (received.Count < 2 && await listener.WaitAsync(TimeSpan.FromSeconds(5)))
        {
        }

        Assert.Equal(["fleeto_ip_blocks", "fleeto_ip_blocks"], received);
    }

    [Fact]
    public async Task The_list_loads_what_is_active()
    {
        await ClearAsync();
        var now = _db.Time.GetUtcNow().UtcDateTime;
        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.IpBlocks.AddRange(
                new IpBlock { Id = Guid.NewGuid(), Network = "81.2.69.0/24", Source = IpBlockSource.Manual, Reason = "a", CreatedAt = now, CreatedByName = "t" },
                new IpBlock { Id = Guid.NewGuid(), Network = "81.2.70.7/32", Source = IpBlockSource.Automatic, Reason = "b", CreatedAt = now.AddHours(-2),
                    ExpiresAt = now.AddHours(-1), CreatedByName = "t" });
            db.IpAllows.Add(new IpAllow { Id = Guid.NewGuid(), Network = "81.2.69.5/32", Description = "office", CreatedAt = now, CreatedByName = "t" });
            await db.SaveChangesAsync();
        }

        var list = new IpBlockList(_db.DataSource, _db.Bus, _db.Time, NullLogger<IpBlockList>.Instance);
        Assert.True(await list.ReloadAsync(CancellationToken.None));
        Assert.Equal((1, 1), (list.BlockCount, list.AllowCount));
        Assert.Equal(IpVerdict.BlockedManual, list.Check(IPAddress.Parse("81.2.69.4")));
        Assert.Equal(IpVerdict.Allowed, list.Check(IPAddress.Parse("81.2.69.5")));
        Assert.Equal(IpVerdict.None, list.Check(IPAddress.Parse("81.2.70.7")));
    }

    [Fact]
    public async Task A_blocklist_never_refuses_a_network_a_user_signed_in_from_in_the_last_30_days()
    {
        await ClearAsync();
        var now = _db.Time.GetUtcNow().UtcDateTime;
        var user = await _db.CreateUserAsync(FleetoRoles.Admin);
        await using (var db = _db.DbFactory.CreateSystem())
        {
            await db.IpFeedEntries.ExecuteDeleteAsync();
            await db.IpFeeds.Where(f => f.Key == IpFeeds.FireHolLevel1)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.Enabled, true).SetProperty(f => f.Version, f => f.Version + 1));
            db.IpFeedEntries.AddRange(
                new IpFeedEntry { Feed = IpFeeds.FireHolLevel1, Network = "81.2.75.0/24" },
                new IpFeedEntry { Feed = IpFeeds.FireHolLevel1, Network = "81.2.76.0/24" },
                new IpFeedEntry { Feed = IpFeeds.FireHolLevel1, Network = "2a01:4f8:aa::/48" });
            db.UserSignInNetworks.AddRange(
                // Yesterday: trusted. Forty days ago: no longer.
                new UserSignInNetwork { UserId = user.Id, Network = "81.2.75.0/24", FirstSeen = now.AddDays(-10), LastSeen = now.AddDays(-1) },
                new UserSignInNetwork { UserId = user.Id, Network = "81.2.76.0/24", FirstSeen = now.AddDays(-60), LastSeen = now.AddDays(-40) },
                new UserSignInNetwork { UserId = user.Id, Network = "2a01:4f8:aa:bb::/64", FirstSeen = now.AddDays(-2), LastSeen = now.AddDays(-2) });
            // A block still holds in a trusted network.
            db.IpBlocks.Add(new IpBlock { Id = Guid.NewGuid(), Network = "81.2.75.30/32", Source = IpBlockSource.Manual, Reason = "a", CreatedAt = now, CreatedByName = "t" });
            await db.SaveChangesAsync();
        }

        try
        {
            var list = new IpBlockList(_db.DataSource, _db.Bus, _db.Time, NullLogger<IpBlockList>.Instance);
            Assert.True(await list.ReloadAsync(CancellationToken.None));
            Assert.Equal(IpVerdict.None, list.Check(IPAddress.Parse("81.2.75.20")));
            Assert.Equal(IpVerdict.BlockedManual, list.Check(IPAddress.Parse("81.2.75.30")));
            Assert.Equal(IpVerdict.BlockedFeed, list.Check(IPAddress.Parse("81.2.76.20")));
            Assert.Equal(IpVerdict.None, list.Check(IPAddress.Parse("2a01:4f8:aa:bb::9")));
            Assert.Equal(IpVerdict.BlockedFeed, list.Check(IPAddress.Parse("2a01:4f8:aa:cc::9")));
        }
        finally
        {
            await using var db = _db.DbFactory.CreateSystem();
            await db.IpFeedEntries.ExecuteDeleteAsync();
            await db.UserSignInNetworks.Where(n => n.UserId == user.Id).ExecuteDeleteAsync();
        }
    }

    private static string InsertSignal(string component) => $"""
        INSERT INTO "SecuritySignals" ("Minute", "Component", "Kind", "Network", "Count") VALUES (now(), '{component}', 'ScannerPath', '81.2.69.1/32', 1)
        """;

    private static string InsertBlock(string source, string network = "81.2.69.0/32") => $"""
        INSERT INTO "IpBlocks" ("Id", "Network", "Source", "Reason", "CreatedAt", "CreatedByName") VALUES (gen_random_uuid(), '{network}', '{source}', 'test', now(), 'test')
        """;

    private static async Task ExpectRefusedAsync(NpgsqlConnection connection, string sql)
    {
        await Execute(connection, "SAVEPOINT refused");
        var error = await Assert.ThrowsAsync<PostgresException>(() => Execute(connection, sql));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        await Execute(connection, "ROLLBACK TO SAVEPOINT refused");
    }

    private async Task EnsureRolesAsync()
    {
        await using var command = _db.DataSource.CreateCommand(string.Join('\n', Hosting.DatabaseRoles.Application.Select(r =>
            $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;")));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task Execute(NpgsqlConnection connection, string sql)
    {
#pragma warning disable CA2100 // test-only statements built from constants
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Signals_that_did_not_fit_are_stored_as_a_number()
    {
        await ClearAsync();
        var recorder = new SecuritySignalRecorder("gateway", _db.Time);
        for (var i = 0; i < SecuritySignalRecorder.MaxKeysPerMinute + 25; i++)
        {
            recorder.Record(SecuritySignalKind.TlsHandshakeFailed, new IPAddress([81, 3, (byte)(i / 256), (byte)(i % 256)]));
        }

        var flusher = new SecuritySignalFlusher(recorder, _db.DataSource, _db.Time, NullLogger<SecuritySignalFlusher>.Instance);
        await flusher.FlushAsync(_db.Time.GetUtcNow().UtcDateTime.AddMinutes(1), CancellationToken.None);

        await using var db = _db.DbFactory.CreateSystem();
        var lost = await db.SecuritySignals.AsNoTracking().SingleAsync(s => s.Kind == SecuritySignalKind.Lost);
        Assert.Equal((SecuritySignal.NoNetwork, 25), (lost.Network, lost.Count));
        await ClearAsync();
    }
}
