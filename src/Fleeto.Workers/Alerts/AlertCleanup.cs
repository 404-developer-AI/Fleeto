using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleeto.Workers.Alerts;

/// <summary>Set-based alert resolutions shared by the check and endpoint health services.</summary>
public static class AlertCleanup
{
    private const string ResolveNotManagedSql = """
        UPDATE "Alerts" a
        SET "State" = 'Resolved', "ResolvedAt" = @now, "UpdatedAt" = @now, "ResolvedReason" = @reason
        WHERE a."Id" IN (
          SELECT o."Id"
          FROM "Alerts" o
          JOIN "Endpoints" e ON e."Id" = o."EndpointId"
          WHERE o."Kind" = @kind AND o."State" <> 'Resolved' AND (@allEndpoints OR e."Tier" <> 'Managed')
          LIMIT @limit)
          AND a."State" <> 'Resolved'
        RETURNING a."Id" AS "Value"
        """;

    /// <summary>
    /// Resolves unresolved alerts of <paramref name="kind"/> on endpoints that are no longer managed: agent-only endpoints,
    /// or every endpoint when the license no longer allows managed behaviour. Runs in the caller's transaction.
    /// At most <paramref name="limit"/> at a time for a kind an endpoint can have many of.
    /// </summary>
    public static Task<List<Guid>> ResolveNotManagedAsync(FleetoDbContext db, AlertKind kind, LicenseStatus license, DateTime now,
        CancellationToken cancellationToken, int limit = int.MaxValue) =>
        db.Database.SqlQueryRaw<Guid>(ResolveNotManagedSql,
                new NpgsqlParameter("now", now),
                new NpgsqlParameter("reason", Checks.CheckEvaluationService.ResolvedReasonNotManaged),
                new NpgsqlParameter("kind", kind.ToString()),
                new NpgsqlParameter("allEndpoints", !license.AllowsManaged),
                new NpgsqlParameter("limit", limit))
            .ToListAsync(cancellationToken);

    /// <summary>Publishes changed alert ids after commit.</summary>
    public static async Task PublishAsync(INotificationBus bus, IEnumerable<Guid> alertIds, CancellationToken cancellationToken)
    {
        foreach (var id in alertIds.Distinct())
        {
            await bus.PublishAsync(NotificationChannels.Alerts, id.ToString(), cancellationToken);
        }
    }
}
