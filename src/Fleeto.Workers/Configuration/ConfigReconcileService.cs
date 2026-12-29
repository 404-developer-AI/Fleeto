using Fleeto.Infrastructure.Data;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Fleeto.Workers.Configuration;

/// <summary>
/// Asks for configurations nobody asked for (0.9.1), so an endpoint never keeps an old one for long:
/// <list type="bullet">
/// <item>every endpoint once a day, which repairs a change that was missed; the signer skips a configuration that did not change;</item>
/// <item>one whose last request failed, at most <see cref="MaxFailuresPerDay"/> times a day;</item>
/// <item>one whose agent runs a newer configuration than the database knows, as after a restore: the signer then signs above it.</item>
/// </list>
/// At most <see cref="MaxPerPass"/> endpoints per pass, so the daily requests spread themselves over the day.
/// </summary>
public sealed class ConfigReconcileService : WorkerLoop
{
    public const int MaxPerPass = 500;
    public const int MaxFailuresPerDay = 6;

    /// <summary>Equal to <c>AgentConfigSigner.MaxVersionLead</c>: the signer follows no agent further.</summary>
    public const long MaxVersionLead = 1_000_000;

    private const string InsertSql = """
        INSERT INTO "SigningRequests" ("Id", "ClientId", "Kind", "SubjectId", "Payload", "RequestedBy", "State", "CreatedAt")
        SELECT gen_random_uuid(), e."ClientId", 'AgentConfig', e."Id", ''::bytea, 'workers', 'Pending', @now
        FROM "Endpoints" e
        LEFT JOIN LATERAL (
          SELECT r."State", r."CreatedAt" FROM "SigningRequests" r
          WHERE r."Kind" = 'AgentConfig' AND r."SubjectId" = e."Id" ORDER BY r."CreatedAt" DESC LIMIT 1) last ON true
        WHERE e."Source" = 'Agent'
          AND NOT EXISTS (SELECT 1 FROM "SigningRequests" w WHERE w."State" = 'Pending' AND w."Kind" = 'AgentConfig' AND w."SubjectId" = e."Id")
          AND (last."CreatedAt" IS NULL OR last."CreatedAt" < @now - interval '1 day'
               OR (last."CreatedAt" < @now - interval '10 minutes'
                   AND (e."AppliedConfigVersion" - e."ConfigVersion" BETWEEN 1 AND @lead
                        OR (last."State" = 'Failed' AND (
                              SELECT count(*) FROM "SigningRequests" f WHERE f."Kind" = 'AgentConfig' AND f."SubjectId" = e."Id"
                                AND f."State" = 'Failed' AND f."CreatedAt" > @now - interval '1 day') < @failures))))
        ORDER BY (e."AppliedConfigVersion" > e."ConfigVersion") DESC, (last."State" = 'Failed') DESC NULLS LAST, last."CreatedAt" NULLS FIRST
        LIMIT @limit
        """;

    private readonly IFleetoDbContextFactory _dbFactory;

    public ConfigReconcileService(IFleetoDbContextFactory dbFactory, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<ConfigReconcileService> logger)
        : base("config-reconcile", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(5);

    /// <summary>It compares the configuration of every endpoint of the instance.</summary>
    protected override TimeSpan MaxRunDuration => TimeSpan.FromMinutes(15);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await RequestAsync(cancellationToken);
        return false;
    }

    /// <summary>Writes the requests that are due. Returns how many.</summary>
    public async Task<int> RequestAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var requested = await db.Database.ExecuteSqlRawAsync(InsertSql,
            [
                new NpgsqlParameter("now", Time.GetUtcNow().UtcDateTime), new NpgsqlParameter("lead", MaxVersionLead),
                new NpgsqlParameter("failures", MaxFailuresPerDay), new NpgsqlParameter("limit", MaxPerPass)
            ], cancellationToken);
        if (requested > 0)
        {
            Logger.LogInformation("Requested the configuration of {Count} endpoint(s) again", requested);
        }

        return requested;
    }
}
