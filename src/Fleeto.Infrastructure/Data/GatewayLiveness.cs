using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Infrastructure.Data;

/// <summary>
/// The last seen of online endpoints (0.9.0, ARCHITECTURE.md §4, Online state and last seen): the gateway no longer writes it per heartbeat,
/// so for an endpoint that is online UI and API show the last sweep of a live gateway heartbeat, which the gateway promises is true
/// (<see cref="GatewayOutageRules.LastSeen"/>). One read of one row.
/// </summary>
public static class GatewayLiveness
{
    /// <summary>The sweep of the gateway heartbeat while the gateway runs; null when it stopped or never ran.</summary>
    public static async Task<DateTime?> LiveSweptAtAsync(FleetoDbContext db, DateTime now, CancellationToken cancellationToken)
    {
        var sweptAt = await db.GatewayHeartbeats.AsNoTracking()
            .Where(h => h.Id == GatewayHeartbeat.SingletonId)
            .Select(h => (DateTime?)h.SweptAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (sweptAt is not { } value)
        {
            return null;
        }

        var utc = DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return GatewayOutageRules.IsAlive(utc, now) ? utc : null;
    }
}
