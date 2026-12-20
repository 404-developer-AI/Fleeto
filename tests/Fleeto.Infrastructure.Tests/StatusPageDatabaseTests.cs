using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// The tables of the public status pages (0.9.0) with the production grants: a client never sees or uses what belongs to another one, the
/// general page is for callers with every client, the history survives, and only the workers read the private key.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class StatusPageDatabaseTests
{
    private const string Web = Hosting.DatabaseRoles.Web;
    private const string Workers = Hosting.DatabaseRoles.Workers;

    private readonly TestDatabase _db;

    public StatusPageDatabaseTests(DatabaseFixture fixture) => _db = fixture.Database;

    private sealed record Setup(Client Client, Site Site, Endpoint Endpoint, StatusPage Page, StatusComponent Component);

    /// <summary>A published page of a new client with one component that rests on one endpoint and has one day of history.</summary>
    private async Task<Setup> PageAsync()
    {
        var client = await _db.CreateClientAsync();
        var site = await _db.CreateSiteAsync(client.Id);
        var endpoint = await _db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-STATUS");
        var now = DateTime.UtcNow;
        var page = new StatusPage
        {
            Id = Guid.NewGuid(), ClientId = client.Id, Title = "Services", Path = StatusPageRules.NewPath("client"), CreatedAt = now, PublishedAt = now
        };
        var component = new StatusComponent { Id = Guid.NewGuid(), StatusPageId = page.Id, ClientId = client.Id, Name = "Mail server", AddedAt = now };
        await using var db = _db.DbFactory.CreateSystem();
        db.StatusPages.Add(page);
        await db.SaveChangesAsync();
        db.StatusComponents.Add(component);
        await db.SaveChangesAsync();
        db.StatusComponentEndpoints.Add(new StatusComponentEndpoint
        {
            Id = Guid.NewGuid(), StatusComponentId = component.Id, ClientId = client.Id, EndpointId = endpoint.Id
        });
        db.StatusComponentDays.Add(new StatusComponentDay
        {
            StatusComponentId = component.Id, ClientId = client.Id, Day = DateOnly.FromDateTime(now), Working = 60
        });
        await db.SaveChangesAsync();
        return new Setup(client, site, endpoint, page, component);
    }

    [Fact]
    public async Task A_caller_sees_the_pages_of_its_own_clients_and_never_the_general_page()
    {
        var own = await PageAsync();
        var other = await PageAsync();
        var general = new StatusPage { Id = Guid.NewGuid(), Title = "Shared services", CreatedAt = DateTime.UtcNow };
        await using (var system = _db.DbFactory.CreateSystem())
        {
            system.StatusPages.Add(general);
            await system.SaveChangesAsync();
        }

        try
        {
            await using var db = _db.DbFactory.Create(new RestrictedClientScope([own.Client.Id]));
            Assert.Equal([own.Page.Id], await db.StatusPages.Select(p => p.Id).ToListAsync());
            Assert.Equal([own.Component.Id], await db.StatusComponents.Select(c => c.Id).ToListAsync());
            Assert.Equal([own.Component.Id], await db.StatusComponentDays.Select(d => d.StatusComponentId).ToListAsync());
            Assert.Equal([own.Endpoint.Id], await db.StatusComponentEndpoints.Select(s => s.EndpointId).ToListAsync());

            db.StatusComponents.Add(new StatusComponent
            {
                Id = Guid.NewGuid(), StatusPageId = other.Page.Id, ClientId = other.Client.Id, Name = "X", AddedAt = DateTime.UtcNow
            });
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync());
        }
        finally
        {
            await using var system = _db.DbFactory.CreateSystem();
            await system.StatusPages.Where(p => p.Id == general.Id).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task A_component_takes_no_endpoint_and_no_page_of_another_client()
    {
        var own = await PageAsync();
        var other = await PageAsync();

        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.StatusComponentEndpoints.Add(new StatusComponentEndpoint
            {
                Id = Guid.NewGuid(), StatusComponentId = own.Component.Id, ClientId = other.Client.Id, EndpointId = other.Endpoint.Id
            });
            await AssertIntegrityAsync(db);
        }

        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.StatusComponents.Add(new StatusComponent
            {
                Id = Guid.NewGuid(), StatusPageId = own.Page.Id, ClientId = other.Client.Id, Name = "X", AddedAt = DateTime.UtcNow
            });
            await AssertIntegrityAsync(db);
        }

        await using (var db = _db.DbFactory.CreateSystem())
        {
            db.StatusEvents.Add(new StatusEvent
            {
                Id = Guid.NewGuid(), StatusPageId = own.Page.Id, ClientId = own.Client.Id, StatusComponentId = other.Component.Id,
                Kind = StatusEventKind.Incident, Title = "X", StartsAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow
            });
            await AssertIntegrityAsync(db);
        }
    }

    [Fact]
    public async Task A_deleted_endpoint_leaves_its_component_and_the_history_stays_until_the_client_goes()
    {
        var setup = await PageAsync();
        await using var db = _db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == setup.Endpoint.Id).ExecuteDeleteAsync();
        Assert.False(await db.StatusComponentEndpoints.AnyAsync(s => s.StatusComponentId == setup.Component.Id));
        Assert.True(await db.StatusComponentDays.AnyAsync(d => d.StatusComponentId == setup.Component.Id));

        await db.Clients.Where(c => c.Id == setup.Client.Id).ExecuteDeleteAsync();
        Assert.False(await db.StatusPages.AnyAsync(p => p.Id == setup.Page.Id));
        Assert.False(await db.StatusComponentDays.AnyAsync(d => d.StatusComponentId == setup.Component.Id));
    }

    [Fact]
    public async Task An_endpoint_that_moves_to_another_client_leaves_its_component()
    {
        var setup = await PageAsync();
        var target = await _db.CreateSiteAsync((await _db.CreateClientAsync()).Id);
        await using (var command = _db.DataSource.CreateCommand("SELECT * FROM fleeto_move_endpoint($1, $2, false, now())"))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = setup.Endpoint.Id });
            command.Parameters.Add(new NpgsqlParameter { Value = target.Id });
            await command.ExecuteNonQueryAsync();
        }

        await using var db = _db.DbFactory.CreateSystem();
        Assert.Equal(target.ClientId, (await db.Endpoints.SingleAsync(e => e.Id == setup.Endpoint.Id)).ClientId);
        Assert.False(await db.StatusComponentEndpoints.AnyAsync(s => s.EndpointId == setup.Endpoint.Id));
        Assert.True(await db.StatusComponentDays.AnyAsync(d => d.StatusComponentId == setup.Component.Id));
    }

    [Fact]
    public async Task Web_manages_pages_but_never_deletes_one_and_never_writes_the_history()
    {
        var setup = await PageAsync();
        Assert.Null(await AsRoleAsync(Web, """UPDATE "StatusPages" SET "Title" = 'Other' WHERE "Id" = $1""", setup.Page.Id));
        AssertRefused(await AsRoleAsync(Web, """DELETE FROM "StatusPages" WHERE "Id" = $1""", setup.Page.Id));
        AssertRefused(await AsRoleAsync(Web, """DELETE FROM "StatusComponents" WHERE "Id" = $1""", setup.Component.Id));
        AssertRefused(await AsRoleAsync(Web, """UPDATE "StatusComponentDays" SET "Down" = 0 WHERE "StatusComponentId" = $1""", setup.Component.Id));
        Assert.Null(await AsRoleAsync(Workers, """UPDATE "StatusComponentDays" SET "Down" = 1 WHERE "StatusComponentId" = $1""", setup.Component.Id));
        AssertRefused(await AsRoleAsync(Workers, """UPDATE "StatusPages" SET "PublishedAt" = now() WHERE "Id" = $1""", setup.Page.Id));
        foreach (var role in new[] { Hosting.DatabaseRoles.Gateway, Hosting.DatabaseRoles.Signer })
        {
            AssertRefused(await AsRoleAsync(role, """SELECT 1 FROM "StatusPages" WHERE "Id" = $1""", setup.Page.Id));
        }
    }

    [Fact]
    public async Task Only_the_workers_read_the_private_status_key()
    {
        Assert.Equal([Workers], DatabaseGrants.Tables["StatusSigningKeys"].Keys);
        Assert.Null(await AsRoleAsync(Web, """SELECT "Id", "PublicKey" FROM "StatusSigningKeys" """));
        AssertRefused(await AsRoleAsync(Web, """SELECT "EncryptedPrivateKey" FROM "StatusSigningKeys" """));
        Assert.Null(await AsRoleAsync(Workers, """SELECT "EncryptedPrivateKey" FROM "StatusSigningKeys" """));
        AssertRefused(await AsRoleAsync(Hosting.DatabaseRoles.Signer, """SELECT "PublicKey" FROM "StatusSigningKeys" """));
    }

    private static async Task AssertIntegrityAsync(FleetoDbContext db)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    private static void AssertRefused(PostgresException? error) => Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error?.SqlState);

#pragma warning disable CA2100 // the statements and roles are constants
    private async Task<PostgresException?> AsRoleAsync(string role, string sql, params object[] values)
    {
        await using var connection = await _db.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var setup = string.Join('\n', Hosting.DatabaseRoles.Application.Select(r =>
            $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{r}') THEN CREATE ROLE {r} NOLOGIN; END IF; END $$;")) +
            DatabaseGrants.BuildSql() + $"\nSET LOCAL ROLE {role};";
        await using (var prepare = new NpgsqlCommand(setup, connection, transaction))
        {
            await prepare.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException ex)
        {
            return ex;
        }
    }
#pragma warning restore CA2100
}
