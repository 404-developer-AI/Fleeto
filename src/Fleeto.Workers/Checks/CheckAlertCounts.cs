using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Checks;

/// <summary>
/// The alerts of checks that opened on one endpoint in the last day, for the limit on them (<see cref="CheckAlertLimits"/>). Read once a batch
/// and only when it matters: an endpoint without a problem costs no query.
/// </summary>
internal sealed class CheckAlertCounts(FleetoDbContext db, Guid endpointId, DateTime now, int escalations)
{
    private readonly Dictionary<(Guid, string), int> _inBatch = [];
    private Dictionary<(Guid, string), int>? _stored;
    private int _total;

    /// <summary>True when an alert was kept open or kept its severity because of the limit.</summary>
    public bool HeldBack { get; set; }

    public int NewEscalations { get; private set; }

    public void Opened((Guid, string) key)
    {
        _inBatch[key] = _inBatch.GetValueOrDefault(key) + 1;
        _total++;
    }

    public void Escalated() => NewEscalations++;

    /// <summary>Whether the endpoint reached its limit of alerts that opened or escalated.</summary>
    public async Task<bool> IsOverAsync(CancellationToken cancellationToken)
    {
        await ReadAsync(cancellationToken);
        return Total >= CheckAlertLimits.MaxPerEndpoint;
    }

    /// <summary>Whether the open alert of a check that is OK stays open.</summary>
    public async Task<bool> KeepsOpenAsync((Guid, string) key, CancellationToken cancellationToken)
    {
        var stored = await ReadAsync(cancellationToken);
        var keeps = CheckAlertLimits.KeepsOpen(Total, stored.GetValueOrDefault(key) + _inBatch.GetValueOrDefault(key));
        HeldBack |= keeps;
        return keeps;
    }

    private int Total => _total + escalations + NewEscalations;

    private async Task<Dictionary<(Guid, string), int>> ReadAsync(CancellationToken cancellationToken)
    {
        if (_stored is null)
        {
            // Alerts this batch opened are not saved yet, so they are not in here.
            var since = now - CheckAlertLimits.Window;
            _stored = (await db.Alerts.AsNoTracking()
                    .Where(a => a.EndpointId == endpointId && a.Kind == AlertKind.Check && a.CheckDefinitionId != null && a.OpenedAt >= since)
                    .GroupBy(a => new { a.CheckDefinitionId, a.Target })
                    .Select(g => new { g.Key.CheckDefinitionId, g.Key.Target, Count = g.Count() })
                    .ToListAsync(cancellationToken))
                .ToDictionary(g => (g.CheckDefinitionId!.Value, g.Target), g => g.Count);
            _total += _stored.Values.Sum();
        }

        return _stored;
    }
}
