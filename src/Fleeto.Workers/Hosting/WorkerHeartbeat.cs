using System.Collections.Concurrent;
using Fleeto.Core.Domain;
using Fleeto.Infrastructure.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Hosting;

/// <summary>
/// Liveness of the workers process. Every loop reports here; the heartbeat file is touched only while every loop has
/// reported within <see cref="MaxSilence"/> or is inside a run that has not exceeded its own maximum duration (a
/// backup may take hours). A loop that stays stuck <see cref="StuckAfter"/> longer ends the process, and Docker starts it again:
/// Compose does not restart a container that is only unhealthy. Measured with the monotonic clock, so setting the clock changes nothing.
/// </summary>
public sealed class WorkerHeartbeat
{
    public static readonly TimeSpan MaxSilence = TimeSpan.FromMinutes(2);

    /// <summary>How much longer than allowed a loop may be silent before the process gives up on it.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, LoopState> _loops = new();
    private readonly TimeProvider _time;
    private readonly long _startedAt;
    private readonly Lock _clockLock = new();
    private DateTimeOffset _furthestStart;

    public WorkerHeartbeat(TimeProvider time)
    {
        _time = time;
        _startedAt = time.GetTimestamp();
        _furthestStart = time.GetUtcNow();
    }

    public void Report(string loop)
    {
        ClockSetBack();
        var now = _time.GetTimestamp();
        _loops.AddOrUpdate(loop, _ => new LoopState(now, null), (_, state) => state with { LastReport = now });
    }

    /// <summary>Marks the start of a run that may take up to <paramref name="maxDuration"/> without reporting.</summary>
    public void BeginRun(string loop, TimeSpan maxDuration) => _loops[loop] = new LoopState(_time.GetTimestamp(), maxDuration);

    public void EndRun(string loop) => _loops[loop] = new LoopState(_time.GetTimestamp(), null);

    /// <summary>Loops that are silent for too long; empty when the process is healthy.</summary>
    public IReadOnlyList<string> StaleLoops() => SilentLoops(TimeSpan.Zero);

    /// <summary>Loops that do not come back by themselves: also the cancellation of their run did not end it.</summary>
    public IReadOnlyList<string> StuckLoops() => SilentLoops(StuckAfter);

    /// <summary>
    /// How far the clock is behind the furthest it was since the process started, null when it is not. Some loops keep the time of their last
    /// work in memory and would wait until that time comes again. Compared with the furthest moment, not with the start: a clock that first
    /// ran ahead and was then corrected is as far behind for them.
    /// </summary>
    public TimeSpan? ClockSetBack()
    {
        // What the clock would have said at the start of the process, going by what it says now.
        var start = _time.GetUtcNow() - _time.GetElapsedTime(_startedAt);
        lock (_clockLock)
        {
            if (start > _furthestStart)
            {
                _furthestStart = start;
            }

            var behind = _furthestStart - start;
            return behind > StoredTimes.Tolerance ? behind : null;
        }
    }

    private IReadOnlyList<string> SilentLoops(TimeSpan extra) => _loops
        .Where(l => _time.GetElapsedTime(l.Value.LastReport) > (l.Value.RunLimit is { } limit && limit > MaxSilence ? limit : MaxSilence) + extra)
        .Select(l => l.Key)
        .ToList();

    /// <param name="LastReport">Timestamp of the monotonic clock.</param>
    /// <param name="RunLimit">Longest the run that is busy may take; null between runs.</param>
    private sealed record LoopState(long LastReport, TimeSpan? RunLimit);
}

/// <summary>
/// Touches the heartbeat file every 30 seconds while all loops are healthy, and stops the process when it cannot recover by itself: a loop
/// that stays stuck, or a clock that was set back. The container starts again and every loop with it.
/// </summary>
public sealed class HeartbeatFileService : BackgroundService
{
    private readonly WorkerHeartbeat _heartbeat;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<HeartbeatFileService> _logger;

    public HeartbeatFileService(WorkerHeartbeat heartbeat, IHostApplicationLifetime lifetime, ILogger<HeartbeatFileService> logger)
    {
        _heartbeat = heartbeat;
        _lifetime = lifetime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reportedStale = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var stale = _heartbeat.StaleLoops();
            if (stale.Count == 0)
            {
                HeartbeatFile.Touch(FleetoComponent.Workers);
                reportedStale = false;
            }
            else if (!reportedStale)
            {
                _logger.LogError("Worker loops stopped reporting: {Loops}. The health check will fail until they recover",
                    string.Join(", ", stale));
                reportedStale = true;
            }

            if (RestartIfNeeded())
            {
                break;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Stops the process when only a new start helps. Returns whether it did.</summary>
    internal bool RestartIfNeeded()
    {
        if (_heartbeat.StuckLoops() is { Count: > 0 } stuck)
        {
            _logger.LogCritical("Worker loops are stuck and do not stop: {Loops}. The workers stop now, so the container starts again",
                string.Join(", ", stuck));
        }
        else if (_heartbeat.ClockSetBack() is { } behind)
        {
            _logger.LogWarning("The clock of the server was set back by {Behind}. The workers stop now, so the container starts again and no work waits for the old time",
                behind);
        }
        else
        {
            return false;
        }

        Environment.ExitCode = 1;
        _lifetime.StopApplication();
        return true;
    }
}
