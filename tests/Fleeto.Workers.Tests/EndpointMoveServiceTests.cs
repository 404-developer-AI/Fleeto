using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Workers.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// After an endpoint moved to another client (0.9.0) the workers give its raw check results the new client, also in chunks TimescaleDB
/// compressed, and leave the results of other endpoints alone.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class EndpointMoveServiceTests
{
    private readonly WorkersFixture _fixture;

    public EndpointMoveServiceTests(WorkersFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Raw_check_results_follow_the_endpoint_also_from_compressed_chunks()
    {
        var (client, site) = await _fixture.CreateClientAndSiteAsync();
        var (other, target) = await _fixture.CreateClientAndSiteAsync();
        var moved = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-MOVED");
        var stays = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-STAYS");
        var cpu = await _fixture.CreateCheckAsync(null, CheckType.CpuUsage, 80, 90);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var time in new[] { _fixture.Now.AddDays(-10), _fixture.Now.AddDays(-5), _fixture.Now })
            {
                foreach (var endpoint in new[] { moved, stays })
                {
                    db.CheckResults.Add(new CheckResult
                    {
                        Time = time, ClientId = client.Id, EndpointId = endpoint.Id, CheckDefinitionId = cpu.Id, AgentTime = time, Value = 1, ConfigVersion = 1
                    });
                }
            }

            await db.SaveChangesAsync();
            if (await db.Database.SqlQueryRaw<bool>("""SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'timescaledb') AS "Value" """).SingleAsync())
            {
                await db.Database.ExecuteSqlRawAsync("""SELECT compress_chunk(c, true) FROM show_chunks('"CheckResults"', older_than => @cutoff) c""",
                    new Npgsql.NpgsqlParameter("cutoff", _fixture.Now.AddDays(-3)));
            }

            Assert.Null(await db.Database.SqlQuery<string?>($"""SELECT fleeto_move_endpoint({moved.Id}, {target.Id}, false, {_fixture.Now}) AS "Value" """).SingleAsync());
        }

        var service = new EndpointMoveService(_fixture.Db.DbFactory, _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<EndpointMoveService>.Instance);
        await service.ProcessAsync(CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(3, await read.CheckResults.CountAsync(r => r.EndpointId == moved.Id && r.ClientId == other.Id));
        Assert.Equal(0, await read.CheckResults.CountAsync(r => r.EndpointId == moved.Id && r.ClientId == client.Id));
        Assert.Equal(3, await read.CheckResults.CountAsync(r => r.EndpointId == stays.Id && r.ClientId == client.Id));
        Assert.False(await read.WorkerWatermarks.AnyAsync(w => w.Name.StartsWith(EndpointMoveSql.ResultsWatermarkPrefix)));
        Assert.Equal(0, await service.ProcessAsync(CancellationToken.None));
    }
}
