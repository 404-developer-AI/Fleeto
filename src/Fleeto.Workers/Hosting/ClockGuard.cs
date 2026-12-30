using Fleeto.Core.Domain;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;

namespace Fleeto.Workers.Hosting;

/// <summary>
/// Tells loops that delete for good whether they may believe the clock (<see cref="ClockRules"/>). A large step ahead is believed after
/// a day in which the clock ran on normally; another step in between starts the day again. Shared by all loops of the process.
/// </summary>
public sealed class ClockGuard
{
    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private (long Timestamp, DateTimeOffset Clock)? _heldSince;

    public ClockGuard(IFleetoDbContextFactory dbFactory, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _time = time;
    }

    /// <summary>Whether the clock is believed now, with the latest time the instance has seen.</summary>
    public async Task<(bool Trusted, DateTimeOffset? LatestSeen)> CheckAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var latest = await LicenseService.LatestSeenAsync(db, cancellationToken);
        DateTimeOffset? seen = latest is { } value ? new DateTimeOffset(value, TimeSpan.Zero) : null;
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!ClockRules.IsLargeStep(seen, now))
            {
                _heldSince = null;
                return (true, seen);
            }

            if (_heldSince is { } held)
            {
                var elapsed = _time.GetElapsedTime(held.Timestamp);
                if ((now - held.Clock - elapsed).Duration() <= StoredTimes.Tolerance)
                {
                    return (elapsed >= ClockRules.SettleTime, seen);
                }
            }

            _heldSince = (_time.GetTimestamp(), now);
            return (false, seen);
        }
    }
}
