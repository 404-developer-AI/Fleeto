using System.Globalization;
using System.Net;
using System.Threading.Channels;
using Fleeto.Infrastructure.Security;
using Fleeto.StatusPages;

namespace Fleeto.StatusHost;

/// <summary>Keeps the pages honest about their age, whether or not anybody sends or asks something.</summary>
public sealed class RefreshLoop(InstanceRegistry instances, ILogger<RefreshLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            foreach (var instance in instances.All)
            {
                try
                {
                    instance.Tick();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Refreshing the pages of instance {InstanceId} failed", instance.Id);
                }
            }
        }
    }
}

/// <summary>Measures every target once a minute, spread over the minute, at most 32 at the same time.</summary>
public sealed class MeasureLoop(InstanceRegistry instances, TargetProbe probe, TimeProvider time, ILogger<MeasureLoop> logger) : BackgroundService
{
    private const int MaxParallel = 32;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RoundAsync((target, token) => probe.MeasureAsync(target, token), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "A round of measurements failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RoundAsync(Func<MeasuringTarget, CancellationToken, Task<ProbeResult>> measure, CancellationToken cancellationToken)
    {
        var rounds = await Task.WhenAll(instances.All.Select(async instance => (Instance: instance, Results: await MeasureAsync(instance, measure, cancellationToken))));
        // Nothing answers and no instance was heard either: it is the line of this server that is gone, which says nothing about the targets.
        var now = time.GetUtcNow().UtcDateTime;
        if (rounds.All(r => r.Results.All(m => m.Result.Outcome != ProbeOutcome.Up) && !r.Instance.HeardSince(now - HostedInstance.SnapshotStale)))
        {
            return;
        }

        foreach (var (instance, results) in rounds)
        {
            instance.Add(results);
        }
    }

    private async Task<IReadOnlyList<(Guid TargetId, DateTime At, ProbeResult Result)>> MeasureAsync(HostedInstance instance,
        Func<MeasuringTarget, CancellationToken, Task<ProbeResult>> measure, CancellationToken cancellationToken)
    {
        var targets = instance.Targets;
        var results = new System.Collections.Concurrent.ConcurrentBag<(Guid TargetId, DateTime At, ProbeResult Result)>();
        var parallel = Math.Max(1, MaxParallel / Math.Max(1, instances.All.Count));
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken },
            async (target, token) =>
            {
                var at = time.GetUtcNow().UtcDateTime;
                try
                {
                    results.Add((target.Id, at, await measure(target, token)));
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // A fault of this server, not an outage of the target: nothing is said about it, and every other target is still measured.
                    logger.LogError(ex, "Measuring target {TargetId} of instance {InstanceId} failed", target.Id, instance.Id);
                }
            });
        return [.. results.OrderBy(r => r.At)];
    }

    /// <summary>Public addresses only, and never the status host itself.</summary>
    public static Func<IPAddress, bool> Allowed(IEnumerable<string> ownAddresses)
    {
        var own = ownAddresses.Select(IPAddress.Parse).ToHashSet();
        return address => NetworkAddressPolicy.IsPublic(address) && !own.Contains(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
    }
}

/// <summary>
/// Who asked for a page, to stop abuse: the time, the address of the visitor, the id of the page and the answer. Never the path, which is a
/// secret. One file per day, kept 7 days. Lines are dropped rather than slowing a visitor down.
/// </summary>
public sealed class AccessLog(StatusHostOptions options, TimeProvider time) : BackgroundService
{
    internal const int DaysKept = 7;
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite });

    private string Folder => Path.Combine(options.DataPath, "access");

    public void Write(IPAddress? visitor, Guid? pageId, int status) => _lines.Writer.TryWrite(string.Create(CultureInfo.InvariantCulture,
        $"{time.GetUtcNow().UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} {visitor} {pageId?.ToString() ?? "-"} {status}"));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (await _lines.Reader.WaitToReadAsync(stoppingToken))
        {
            var batch = new List<string>();
            while (batch.Count < 1000 && _lines.Reader.TryRead(out var line))
            {
                batch.Add(line);
            }

            try
            {
                Directory.CreateDirectory(Folder);
                var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
                await File.AppendAllLinesAsync(Path.Combine(Folder, $"{today:yyyy-MM-dd}.log"), batch, stoppingToken);
                DeleteOld(today);
            }
            catch (IOException)
            {
                // A full disk must not stop the pages.
            }
        }
    }

    internal void DeleteOld(DateOnly today)
    {
        foreach (var file in Directory.EnumerateFiles(Folder, "*.log"))
        {
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && day <= today.AddDays(-DaysKept))
            {
                File.Delete(file);
            }
        }
    }
}
