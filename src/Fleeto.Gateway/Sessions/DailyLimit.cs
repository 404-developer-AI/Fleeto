using System.Collections.Concurrent;

namespace Fleeto.Gateway.Sessions;

/// <summary>
/// What one endpoint may use of something in a day, or in the period given. Kept in memory per endpoint, so it holds over reconnects and starts again only with the
/// gateway, which an endpoint cannot restart. A day starts with the first use after the day before it ended.
/// </summary>
internal sealed class DailyLimit
{
    private readonly TimeSpan _day;
    private const int PruneAbove = 20_000;

    private sealed class Use
    {
        public DateTime Start;
        public long Taken;
        public bool Reported;
    }

    private readonly ConcurrentDictionary<Guid, Use> _uses = new();
    private readonly TimeProvider _time;
    private readonly long _max;
    private long _prunedTicks;

    public DailyLimit(TimeProvider time, long max, TimeSpan? period = null)
    {
        _day = period ?? TimeSpan.FromHours(24);
        _time = time;
        _max = max;
    }

    /// <summary>Takes the amount when it still fits in the day of the endpoint.</summary>
    public bool TryTake(Guid endpointId, long amount)
    {
        Prune();
        var use = _uses.GetOrAdd(endpointId, _ => new Use());
        lock (use)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            if (Ended(use, now))
            {
                (use.Start, use.Taken, use.Reported) = (now, 0, false);
            }

            if (amount > _max - use.Taken)
            {
                return false;
            }

            use.Taken += amount;
            return true;
        }
    }

    /// <summary>Gives back what was taken for something that was not stored after all.</summary>
    public void Return(Guid endpointId, long amount)
    {
        if (_uses.TryGetValue(endpointId, out var use))
        {
            lock (use)
            {
                use.Taken = Math.Max(0, use.Taken - amount);
            }
        }
    }

    /// <summary>True for the first caller since the day of the endpoint started, so reaching the limit is reported once.</summary>
    public bool FirstReport(Guid endpointId)
    {
        if (!_uses.TryGetValue(endpointId, out var use))
        {
            return false;
        }

        lock (use)
        {
            return !use.Reported && (use.Reported = true);
        }
    }

    /// <summary>The report could not be written: the next one tries again.</summary>
    public void ReportFailed(Guid endpointId)
    {
        if (_uses.TryGetValue(endpointId, out var use))
        {
            lock (use)
            {
                use.Reported = false;
            }
        }
    }

    // A clock that was set back starts a new day instead of a day that never ends.
    private bool Ended(Use use, DateTime now) => now - use.Start >= _day || now < use.Start;

    /// <summary>Forgets endpoints whose day ended, at most once an hour.</summary>
    private void Prune()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var last = Interlocked.Read(ref _prunedTicks);
        if (_uses.Count <= PruneAbove || now.Ticks - last < TimeSpan.TicksPerHour || Interlocked.CompareExchange(ref _prunedTicks, now.Ticks, last) != last)
        {
            return;
        }

        foreach (var (id, use) in _uses)
        {
            lock (use)
            {
                if (Ended(use, now))
                {
                    _uses.TryRemove(id, out _);
                }
            }
        }
    }
}
