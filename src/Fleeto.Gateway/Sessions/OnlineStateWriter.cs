using Fleeto.Core.Performance;
using Fleeto.Infrastructure.Performance;
using Npgsql;

namespace Fleeto.Gateway.Sessions;

/// <summary>
/// Keeps the online state in the database true while the gateway runs (0.9.0, ARCHITECTURE.md §4, Online state and last seen). Heartbeats
/// of agents and watchdogs only touch memory and the endpoint row is written when a session opens or ends, so this writer does what is left:
/// every 10 seconds it writes the disconnects that could not be written when they happened, and every minute (or at once after the heartbeat
/// of the gateway failed) it reconciles the database with the connections both ways.
/// </summary>
public sealed class OnlineStateWriter : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(1);

    private readonly AgentSessionManager _sessions;
    private readonly TimeProvider _time;
    private readonly ILogger<OnlineStateWriter> _logger;

    public OnlineStateWriter(AgentSessionManager sessions, TimeProvider time, ILogger<OnlineStateWriter> logger)
    {
        _sessions = sessions;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastReconcile = _time.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_sessions.IsReady)
            {
                continue;
            }

            var reconcile = _sessions.TakeReconcileRequest() || _time.GetUtcNow() - lastReconcile >= ReconcileInterval;
            if (reconcile)
            {
                lastReconcile = _time.GetUtcNow();
            }

            await PassAsync(reconcile, stoppingToken);
        }
    }

    /// <summary>One pass. Failures are logged; what was not written waits for the next pass.</summary>
    internal async Task<int> PassAsync(bool reconcile, CancellationToken cancellationToken)
    {
        if (_sessions.PendingOfflineCount == 0 && !reconcile)
        {
            return 0;
        }

        // The performance monitor (0.7.0): one batch per pass that changed something, with the rows it changed.
        var scope = PerfContext.Begin(PerfKeys.GatewaySource("online-state"));
        var changed = 0;
        try
        {
            changed += await _sessions.RetryPendingOfflineAsync(cancellationToken);
            if (reconcile)
            {
                changed += await _sessions.ReconcileAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            _logger.LogWarning(ex, "Could not bring the online state of {Count} endpoint(s) up to date; trying again with the next pass",
                Math.Max(1, _sessions.PendingOfflineCount));
            if (reconcile)
            {
                _sessions.RequestReconcile();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (changed > 0)
        {
            Perf.Recorder.Complete(PerfCollector.AgentChannel, PerfKind.Batch, "online-state", string.Empty, scope, error: false, bytes: changed);
        }
        else
        {
            scope.Dispose();
        }

        return changed;
    }
}
