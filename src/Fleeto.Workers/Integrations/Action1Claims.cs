using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Integrations;

/// <summary>
/// Decides when an Action1 endpoint may follow a Fleeto endpoint into the organization of another client. The Action1 id
/// a Fleeto agent reports is only the word of that agent: a hostile or cloned agent can report the id of a machine of
/// another client. A record of the old client that went offline proves nothing either: a machine that is switched off looks
/// the same. So every move between clients waits for an admin, who confirms it in Settings, Integrations with what Fleeto
/// knows about it. While an endpoint of another client that reports the same id is still in use, it cannot be confirmed.
/// Used by the patch sync when it queues a move and again by the follow pass before it asks Action1, so both judge the same way.
/// </summary>
internal static class Action1Claims
{
    /// <summary>
    /// How long the record left behind may still have been seen after the new endpoint enrolled: the installer of the new
    /// enrollment stops the old agent around the same moment.
    /// </summary>
    public static readonly TimeSpan EnrollmentOverlap = TimeSpan.FromMinutes(15);

    /// <summary>One Fleeto endpoint whose agent reports an Action1 id.</summary>
    public sealed record Claimant(Guid EndpointId, Guid ClientId, string Hostname, EndpointTier Tier, DateTime ReceivedAt, bool IsOnline,
        DateTime? LastSeenAt, DateTime EnrolledAt, Guid? MovedFromClientId = null);

    /// <summary>
    /// A wanted move of an Action1 endpoint to the organization of <see cref="Owner"/>'s client. <see cref="Reason"/> is what an admin
    /// reads: what Fleeto knows and the next step. <see cref="CanConfirm"/> is false while an admin has to clear something up first.
    /// </summary>
    public sealed record Move(Claimant Owner, string TargetTenant, string Reason, bool CanConfirm)
    {
        /// <summary>True when an admin confirmed exactly this move: into this client, for the endpoint that claims the agent now.</summary>
        public bool IsConfirmed(IntegrationOperation operation) =>
            CanConfirm && operation.ConfirmedAt is not null && operation.ClaimedByEndpointId == Owner.EndpointId &&
            operation.TargetClientId == Owner.ClientId;
    }

    /// <summary>The endpoints that report each of the Action1 ids, by the id in lower case. One query, no calls to Action1.</summary>
    public static async Task<ILookup<string, Claimant>> ReadAsync(FleetoDbContext db, IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken)
    {
        var rows = await (from i in db.InventorySnapshots
                          join e in db.Endpoints on i.EndpointId equals e.Id
                          where keys.Contains(i.Action1AgentId.ToLower())
                          select new
                          {
                              Key = i.Action1AgentId.ToLower(),
                              e.Id, e.ClientId, e.Hostname, e.Tier, i.ReceivedAt, e.IsOnline, e.LastSeenAt, e.EnrolledAt,
                              e.MovedFromClientId
                          })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(r => r.Key,
            r => new Claimant(r.Id, r.ClientId, r.Hostname, r.Tier, r.ReceivedAt, r.IsOnline, r.LastSeenAt, r.EnrolledAt,
                r.MovedFromClientId));
    }

    /// <summary>
    /// Whether the Action1 endpoint that Action1 holds in <paramref name="sourceTenant"/> should move, and what an admin has to know
    /// to confirm it. Null when no move is wanted: the newest reporter is not managed, its client is not mapped, or it
    /// is already in the organization of that client.
    /// </summary>
    public static Move? Decide(IEnumerable<Claimant> claimants, string sourceTenant, IReadOnlyDictionary<Guid, string> tenantOfClient)
    {
        var all = claimants.ToList();
        if (all.Count == 0)
        {
            return null;
        }

        var owner = all.OrderByDescending(c => c.ReceivedAt).ThenByDescending(c => c.EnrolledAt).First();
        if (owner.Tier != EndpointTier.Managed || !tenantOfClient.TryGetValue(owner.ClientId, out var target) || target == sourceTenant)
        {
            return null;
        }

        var others = all.Where(c => c.EndpointId != owner.EndpointId).ToList();
        var live = others.FirstOrDefault(o => o.ClientId != owner.ClientId && !LeftBehind(o, owner));
        if (live is not null)
        {
            return new Move(owner, target,
                $"Endpoint {live.Hostname} of another client reports the same Action1 agent and is still in use, so Fleeto cannot tell " +
                $"which machine runs it and does not move it to the organization of {owner.Hostname}. Check which machine runs this " +
                "Action1 agent, delete the endpoint that does not, and dismiss this here; Fleeto checks again every 6 hours.",
                false);
        }

        var sourceClients = tenantOfClient.Where(t => t.Value == sourceTenant).Select(t => t.Key).ToHashSet();
        const string next = "Confirm the move when you know the machine now belongs to this client; otherwise dismiss this here.";
        if (others.Where(o => sourceClients.Contains(o.ClientId)).OrderByDescending(o => o.LastSeenAt).FirstOrDefault() is { } left)
        {
            var seen = left.LastSeenAt is { } at ? FormattableString.Invariant($"last seen {at:yyyy-MM-dd HH:mm} UTC") : "never seen";
            return new Move(owner, target,
                $"Endpoint {left.Hostname} of the client Action1 holds this endpoint under reported the same Action1 agent and is offline " +
                $"({seen}). It can be the same machine, enrolled again as {owner.Hostname}, or another one that is switched off. {next}", true);
        }

        if (others.Count == 0 && owner.MovedFromClientId is { } from && sourceClients.Contains(from))
        {
            return new Move(owner, target, $"A user moved {owner.Hostname} to this client in Fleeto. {next}", true);
        }

        return new Move(owner, target,
            "Action1 holds this endpoint in the organization of another client, and no endpoint of that client reported its " +
            $"Action1 agent before {owner.Hostname} did, so Fleeto does not move it on the word of one agent. {next}", true);
    }

    /// <summary>
    /// Why Fleeto must not remove an Action1 endpoint for one of its own endpoints, or null when it may. Removing it uninstalls the agent of
    /// whichever machine runs it, and the id is only the word of an agent: as long as any other endpoint of any client, managed or not and
    /// online or not, reports the same id or holds its patch state, the agent may be the one of that machine. Asked right before every removal.
    /// </summary>
    /// <param name="own">The endpoint the removal is for; null when it is not known, and it may be deleted already.</param>
    /// <param name="ownClientId">The client the reason is shown for; null when it is not known.</param>
    public static async Task<string?> RemovalProblemAsync(FleetoDbContext db, string externalId, Guid? own, Guid? ownClientId,
        CancellationToken cancellationToken)
    {
        var other = (await HoldersAsync(db, externalId, cancellationToken)).Where(h => h.EndpointId != own)
            .OrderByDescending(h => h.ClientId == ownClientId).ThenBy(h => h.Hostname, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (other is null)
        {
            return null;
        }

        // The people of one client never read the name of a machine of another.
        var name = other.ClientId == ownClientId ? $"Endpoint {other.Hostname}" : "An endpoint of another client";
        return $"{name} has the same Action1 agent, so nothing was removed: it would take the agent from that machine. Check which machine " +
               "runs this Action1 agent, delete the endpoint in Fleeto that does not, and remove the agent again or in the Action1 console.";
    }

    /// <summary>An endpoint that reports an Action1 id, or holds the patch state of it.</summary>
    public sealed record IdHolder(Guid EndpointId, Guid ClientId, string Hostname);

    /// <summary>Every endpoint that reports the Action1 id, or holds the patch state of it.</summary>
    public static async Task<IReadOnlyList<IdHolder>> HoldersAsync(FleetoDbContext db, string externalId,
        CancellationToken cancellationToken)
    {
        var key = externalId.ToLowerInvariant();
        return [.. (await db.Endpoints.AsNoTracking()
                .Where(e => db.InventorySnapshots.Any(i => i.EndpointId == e.Id && i.Action1AgentId.ToLower() == key) ||
                            db.EndpointPatchStates.Any(s => s.EndpointId == e.Id && s.ExternalEndpointId.ToLower() == key))
                .Select(e => new { e.Id, e.ClientId, e.Hostname })
                .ToListAsync(cancellationToken))
            .Select(e => new IdHolder(e.Id, e.ClientId, e.Hostname))];
    }

    /// <summary>One endpoint of a client that reports an Action1 id. <see cref="HoldsSince"/> is set when it has the patch state of that id.</summary>
    public sealed record Reporter(Endpoint Endpoint, DateTime ReceivedAt, DateTime? HoldsSince);

    /// <summary>
    /// Which of the endpoints of one client that report the same Action1 id gets its patch state. The endpoint that has it keeps it while it
    /// is online, however often another one reports the id: when an inventory arrives is up to the agent. Once the holder is offline, an endpoint
    /// that is online takes over, as after enrolling a machine again. Without a holder the endpoint that is online and reported last.
    /// </summary>
    public static Endpoint Holder(IReadOnlyCollection<Reporter> reporters)
    {
        var newest = reporters.OrderByDescending(r => r.Endpoint.IsOnline).ThenByDescending(r => r.ReceivedAt).ThenBy(r => r.Endpoint.Id).First();
        var holder = reporters.Where(r => r.HoldsSince is not null)
            .OrderByDescending(r => r.Endpoint.IsOnline).ThenByDescending(r => r.HoldsSince).ThenBy(r => r.Endpoint.Id).FirstOrDefault();
        return holder is not null && (holder.Endpoint.IsOnline || !newest.Endpoint.IsOnline) ? holder.Endpoint : newest.Endpoint;
    }

    /// <summary>The managed endpoints of the client that report an Action1 id, by that id.</summary>
    public static async Task<ILookup<string, Reporter>> ReportersAsync(FleetoDbContext db, Guid clientId, string? action1Id,
        CancellationToken cancellationToken)
    {
        var inventories = db.InventorySnapshots.Where(i => i.Action1AgentId != string.Empty);
        if (action1Id?.ToLowerInvariant() is { } key)
        {
            inventories = inventories.Where(i => i.Action1AgentId.ToLower() == key);
        }

        var rows = await db.Endpoints
            .Where(e => e.ClientId == clientId && e.Tier == EndpointTier.Managed)
            .Join(inventories, e => e.Id, i => i.EndpointId, (e, i) => new { Endpoint = e, i.Action1AgentId, i.ReceivedAt })
            .ToListAsync(cancellationToken);
        var ids = rows.Select(r => r.Endpoint.Id).ToList();
        var held = await db.EndpointPatchStates.AsNoTracking()
            .Where(s => s.ClientId == clientId && s.Engine == PatchEngine.Action1 && ids.Contains(s.EndpointId))
            .Select(s => new { s.EndpointId, s.ExternalEndpointId, s.UpdatedAt })
            .ToDictionaryAsync(s => s.EndpointId, cancellationToken);
        return rows.ToLookup(r => r.Action1AgentId,
            r => new Reporter(r.Endpoint, r.ReceivedAt,
                held.TryGetValue(r.Endpoint.Id, out var state) &&
                string.Equals(state.ExternalEndpointId, r.Action1AgentId, StringComparison.OrdinalIgnoreCase)
                    ? state.UpdatedAt
                    : null),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when <paramref name="other"/> can be the record a machine left behind when it was enrolled again as
    /// <paramref name="owner"/>: offline, and not seen since shortly after the new enrollment. It proves nothing on its own.
    /// </summary>
    private static bool LeftBehind(Claimant other, Claimant owner) =>
        !other.IsOnline && (other.LastSeenAt ?? DateTime.MinValue) <= owner.EnrolledAt + EnrollmentOverlap;
}
