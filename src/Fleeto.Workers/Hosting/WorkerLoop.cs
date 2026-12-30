using System.Globalization;
using System.Threading.Channels;
using Fleeto.Core.Performance;
using Fleeto.Infrastructure.Performance;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Hosting;

/// <summary>
/// Base class of every workers loop. Runs <see cref="RunOnceAsync"/> on an interval and whenever <see cref="Wake"/> is
/// called (a notification arrived). A failed run is logged and retried with exponential backoff; an exception never
/// leaves the loop, so one broken job cannot stop the host or the other loops. The loop reports to the
/// <see cref="WorkerHeartbeat"/> at least every 30 seconds.
/// <para>
/// A run that passes <see cref="MaxRunDuration"/> is cancelled and counts as failed, so a connection that stops halfway an answer never
/// holds a loop until somebody restarts the workers. The waits are measured with the monotonic clock: setting the clock of the VPS
/// back or ahead neither holds a loop up nor hurries it.
/// </para>
/// <para>
/// Every run is measured by the performance monitor (0.7.0) as <c>worker:&lt;Name&gt;</c>: its duration, its database work and
/// whether it failed. A loop added later is measured the same way without doing anything; idle runs (under 25 ms without a
/// query) are left out.
/// </para>
/// </summary>
public abstract class WorkerLoop : BackgroundService
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly WorkerHeartbeat _heartbeat;

    protected WorkerLoop(string name, WorkerHeartbeat heartbeat, TimeProvider time, ILogger logger)
    {
        Name = name;
        _heartbeat = heartbeat;
        Time = time;
        Logger = logger;
    }

    /// <summary>Loop name for logs and the heartbeat.</summary>
    public string Name { get; }

    protected TimeProvider Time { get; }
    protected ILogger Logger { get; }

    /// <summary>Time between runs when nothing wakes the loop.</summary>
    protected abstract TimeSpan Interval { get; }

    /// <summary>Longest a single run may take. After it the run is cancelled; one that goes on all the same makes the process unhealthy.</summary>
    protected virtual TimeSpan MaxRunDuration => TimeSpan.FromMinutes(5);

    /// <summary>
    /// Longest wait before the first run after start-up. Every loop waits a fixed share of it derived from its name, so the
    /// loops do not all run their first pass in the same second. A notification (<see cref="Wake"/>) still runs a loop at once.
    /// </summary>
    internal static readonly TimeSpan StartSpread = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Wait before the first run. Why: after a restart some 40 loops ran their first pass at once and queued 150 work items
    /// on a thread pool that starts with one thread per core, so every first run took seconds (performance export 2026-11-04).
    /// </summary>
    protected virtual TimeSpan FirstRunDelay => FirstRunDelayFor(Name, Interval);

    /// <summary>A stable share of <see cref="StartSpread"/> for a loop name, never longer than the loop's interval.</summary>
    internal static TimeSpan FirstRunDelayFor(string name, TimeSpan interval)
    {
        // FNV-1a: string.GetHashCode is randomized per process, and a stable offset keeps the spread the same on every start.
        var hash = 2166136261u;
        foreach (var c in name)
        {
            hash = (hash ^ c) * 16777619u;
        }

        var spread = interval < StartSpread ? interval : StartSpread;
        return TimeSpan.FromTicks((long)(spread.Ticks * (hash % 1000) / 1000.0));
    }

    /// <summary>One pass. Returns true when more work is waiting, so the loop runs again at once.</summary>
    protected abstract Task<bool> RunOnceAsync(CancellationToken cancellationToken);

    /// <summary>Called once before the first run, e.g. to subscribe to notifications. Must not throw.</summary>
    protected virtual void OnStarting()
    {
    }

    /// <summary>Called when the host stops, e.g. to dispose subscriptions.</summary>
    protected virtual void OnStopping()
    {
    }

    /// <summary>Whether the host is stopping: tells a run that was cancelled for that from one that passed <see cref="MaxRunDuration"/>.</summary>
    protected bool HostIsStopping { get; private set; }

    /// <summary>Requests a run as soon as the current one has finished. Safe from any thread.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>A run shorter than this without a query or more work waiting is idle and not measured.</summary>
    internal static readonly TimeSpan IdleRun = TimeSpan.FromMilliseconds(25);

    private void Measure(PerfScope run, bool more, bool failed)
    {
        run.Dispose();
        if (!failed && !more && run.DbCount == 0 && run.ElapsedMs < IdleRun.TotalMilliseconds)
        {
            return;
        }

        Perf.Recorder.Complete(PerfCollector.Workers, PerfKind.WorkerRun, Name,
            ((long)Interval.TotalSeconds).ToString(CultureInfo.InvariantCulture), run, failed);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Why: BackgroundService.StartAsync runs ExecuteAsync synchronously up to the first await; yield so a slow
        // first run never delays host start-up or the other loops.
        await Task.Yield();

        using var stopping = stoppingToken.Register(() => HostIsStopping = true);
        _heartbeat.Report(Name);
        try
        {
            OnStarting();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Loop {Loop} could not subscribe to notifications; it continues on its interval", Name);
        }

        var backoff = TimeSpan.FromSeconds(5);
        var waitedFrom = Time.GetTimestamp();
        var waitFor = FirstRunDelay;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                _heartbeat.Report(Name);
                if (Time.GetElapsedTime(waitedFrom) >= waitFor)
                {
                    var run = PerfContext.Begin(PerfKeys.WorkerSource(Name));
                    var more = false;
                    var failed = false;
                    using var limit = new CancellationTokenSource(MaxRunDuration, Time);
                    using var runCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, limit.Token);
                    try
                    {
                        _heartbeat.BeginRun(Name, MaxRunDuration);
                        more = await RunOnceAsync(runCts.Token);
                        backoff = TimeSpan.FromSeconds(5);
                        waitFor = more ? TimeSpan.Zero : Interval;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        if (limit.IsCancellationRequested)
                        {
                            Logger.LogError(ex, "Loop {Loop} did not finish within {Limit} and was stopped; retrying in {Backoff}", Name, MaxRunDuration, backoff);
                        }
                        else
                        {
                            Logger.LogError(ex, "Loop {Loop} failed; retrying in {Backoff}", Name, backoff);
                        }

                        waitFor = backoff;
                        backoff = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, backoff.Ticks * 2));
                    }
                    finally
                    {
                        waitedFrom = Time.GetTimestamp();
                        _heartbeat.EndRun(Name);
                        Measure(run, more, failed);
                    }
                }

                var wait = waitFor - Time.GetElapsedTime(waitedFrom);
                if (wait <= TimeSpan.Zero)
                {
                    continue;
                }

                if (wait > ReportInterval)
                {
                    wait = ReportInterval;
                }

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var woken = _wake.Reader.WaitToReadAsync(waitCts.Token).AsTask();
                var delay = Task.Delay(wait, Time, waitCts.Token);
                var completed = await Task.WhenAny(woken, delay);
                await waitCts.CancelAsync();

                if (completed == woken && woken.IsCompletedSuccessfully && _wake.Reader.TryRead(out _))
                {
                    // A wake-up during backoff does not skip the backoff: the database may still be down.
                    if (backoff <= TimeSpan.FromSeconds(5))
                    {
                        waitFor = TimeSpan.Zero;
                    }
                }
            }
        }
        finally
        {
            OnStopping();
        }
    }
}
