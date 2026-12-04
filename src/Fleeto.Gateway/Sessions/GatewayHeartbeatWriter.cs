using Fleeto.Gateway.Data;
using Npgsql;

namespace Fleeto.Gateway.Sessions;

/// <summary>
/// The heartbeat of the gateway (0.9.0, ARCHITECTURE.md §4, Online state and last seen): every 10 seconds one row with the time of the last
/// sweep of silent sessions and the number of connections. The workers mark every endpoint offline when the sweep in it grows older than
/// <see cref="Core.Domain.GatewayOutageRules.HeartbeatStaleAfter"/>, so it replaces a write per endpoint per heartbeat. It runs on a
/// connection it keeps for itself, so a pool exhausted by a reconnect storm never makes the workers believe the gateway is gone; a write that
/// fails asks the online state writer to reconcile, which repairs what the workers marked offline meanwhile.
/// </summary>
public sealed class GatewayHeartbeatWriter : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly AgentSessionManager _sessions;
    private readonly GatewayStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<GatewayHeartbeatWriter> _logger;
    private NpgsqlConnection? _connection;
    private bool _failing;

    public GatewayHeartbeatWriter(AgentSessionManager sessions, GatewayStore store, TimeProvider time, ILogger<GatewayHeartbeatWriter> logger)
    {
        _sessions = sessions;
        _store = store;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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

            if (_sessions.IsReady)
            {
                await WriteAsync(stoppingToken);
            }
        }

        await CloseConnectionAsync();
    }

    /// <summary>Writes the heartbeat once. Returns false when it could not.</summary>
    internal async Task<bool> WriteAsync(CancellationToken cancellationToken)
    {
        try
        {
            _connection ??= await _store.OpenHeartbeatConnectionAsync(cancellationToken);
            var written = await GatewayStore.WriteHeartbeatAsync(_connection, _sessions.BootId, _sessions.LastSweptAt, _sessions.Count,
                _sessions.WatchdogCount, cancellationToken);
            if (!written)
            {
                // Only one gateway runs per instance; another one starting took the row over.
                _logger.LogError("The heartbeat row of the gateway belongs to another run; this gateway no longer vouches for its connections");
            }
            else if (_failing)
            {
                _failing = false;
                _logger.LogInformation("The heartbeat of the gateway is written again");
            }

            return written;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            if (!_failing)
            {
                _failing = true;
                _logger.LogWarning(ex, "Could not write the heartbeat of the gateway; the workers mark every agent offline when it stays away");
            }

            await CloseConnectionAsync();
            _sessions.RequestReconcile();
            return false;
        }
    }

    private async Task CloseConnectionAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }

    public override void Dispose()
    {
        _connection?.Dispose();
        base.Dispose();
    }
}
