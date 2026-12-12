using Fleeto.Infrastructure.Data;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fleeto.Workers.Endpoints;

/// <summary>
/// Finishes the move of an endpoint to another client (0.9.0, <see cref="EndpointMoveSql"/>), every 15 seconds: gives its raw check
/// results the new client. "CheckResults" is a hypertable that TimescaleDB compresses after 3 days, so this can be a million rows; it is
/// done here in windows of a day, the newest first, instead of holding up the move. Until a window is done its results are visible to
/// nobody: every reader filters on the client, and the endpoint is no longer in the old one.
/// <para>
/// The work is a watermark per endpoint that the move writes. It goes only once every window is done and the endpoint did not move
/// again meanwhile, so a pass that fails is repeated.
/// </para>
/// </summary>
public sealed class EndpointMoveService : WorkerLoop
{
    private const string TimescaleInstalledSql = """SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'timescaledb') AS "Value" """;

    private const string DecompressWithoutLimitSql = """
        SELECT set_config('timescaledb.max_tuples_decompressed_per_dml_transaction', '0', true)
        """;

    private const string OldestSql = """
        SELECT min("Time") AS "Value" FROM "CheckResults" WHERE "EndpointId" = @endpointId AND "ClientId" <> @clientId
        """;

    // The endpoint and a time range are always in the statement itself, so only a few compressed batches are touched (RetentionService).
    private const string MoveWindowSql = """
        UPDATE "CheckResults" SET "ClientId" = @clientId
        WHERE "EndpointId" = @endpointId AND "Time" >= @from AND "Time" < @to AND "ClientId" <> @clientId
        """;

    private readonly IFleetoDbContextFactory _dbFactory;

    public EndpointMoveService(IFleetoDbContextFactory dbFactory, WorkerHeartbeat heartbeat, TimeProvider time, ILogger<EndpointMoveService> logger)
        : base("endpoint-move", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(15);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await ProcessAsync(cancellationToken);
        return false;
    }

    /// <summary>Moves the check results of every endpoint that moved to another client. Returns the number of results.</summary>
    public async Task<int> ProcessAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var waiting = await db.WorkerWatermarks.AsNoTracking()
            .Where(w => w.Name.StartsWith(EndpointMoveSql.ResultsWatermarkPrefix))
            .OrderBy(w => w.UpdatedAt)
            .Select(w => new { w.Name, w.Value })
            .ToListAsync(cancellationToken);
        if (waiting.Count == 0)
        {
            return 0;
        }

        var timescale = await db.Database.SqlQueryRaw<bool>(TimescaleInstalledSql).SingleAsync(cancellationToken);
        var total = 0;
        foreach (var item in waiting)
        {
            if (Guid.TryParseExact(item.Name[EndpointMoveSql.ResultsWatermarkPrefix.Length..], "N", out var endpointId))
            {
                // A deleted endpoint has nothing left to move: retention purges its results.
                var clientId = await db.Endpoints.AsNoTracking().Where(e => e.Id == endpointId).Select(e => (Guid?)e.ClientId)
                    .SingleOrDefaultAsync(cancellationToken);
                if (clientId is { } client)
                {
                    var moved = await MoveResultsAsync(endpointId, client, timescale, cancellationToken);
                    total += moved;
                    Logger.LogInformation("Endpoint {EndpointId} moved to another client: {Count} check results moved with it", endpointId, moved);
                }
            }

            await db.WorkerWatermarks.Where(w => w.Name == item.Name && w.Value == item.Value).ExecuteDeleteAsync(cancellationToken);
        }

        return total;
    }

    private async Task<int> MoveResultsAsync(Guid endpointId, Guid clientId, bool timescale, CancellationToken cancellationToken)
    {
        DateTime? oldest;
        await using (var db = _dbFactory.CreateSystem())
        {
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            oldest = await db.Database.SqlQueryRaw<DateTime?>(OldestSql, new NpgsqlParameter("endpointId", endpointId),
                new NpgsqlParameter("clientId", clientId)).SingleAsync(cancellationToken);
        }

        var total = 0;
        // Results are stamped on ingest, so never far in the future; a margin of a day costs one empty statement.
        for (var to = Time.GetUtcNow().UtcDateTime.AddDays(1); oldest is { } first && to > first; to = to.AddDays(-1))
        {
            await using var db = _dbFactory.CreateSystem();
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (timescale)
            {
                await db.Database.ExecuteSqlRawAsync(DecompressWithoutLimitSql, cancellationToken);
            }

            total += await db.Database.ExecuteSqlRawAsync(MoveWindowSql,
                [new NpgsqlParameter("endpointId", endpointId), new NpgsqlParameter("clientId", clientId), new NpgsqlParameter("from", to.AddDays(-1)),
                    new NpgsqlParameter("to", to)], cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return total;
    }
}
