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

/// <summary>
/// Measures every target once a minute. Every instance has a loop and places of its own, so targets of one that do not answer never hold back
/// the measurements of another.
/// </summary>
public sealed class MeasureLoop(InstanceRegistry instances, TargetProbe probe, TimeProvider time, ILogger<MeasureLoop> logger) : BackgroundService
{
    private const int MaxParallel = 32;

    /// <summary>With 10 places, 200 targets that all run into the timeout of 10 seconds are done before their results are too old.</summary>
    private const int MinPerInstance = 10;

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private long _lastUp;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        RunAsync((target, token) => probe.MeasureAsync(target, token), stoppingToken);

    internal Task RunAsync(Func<MeasuringTarget, CancellationToken, Task<ProbeResult>> measure, CancellationToken stoppingToken) =>
        Task.WhenAll(instances.All.Select(instance => RunAsync(instance, measure, stoppingToken)));

    private async Task RunAsync(HostedInstance instance, Func<MeasuringTarget, CancellationToken, Task<ProbeResult>> measure, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await RoundAsync(instance, measure, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "A round of measurements of instance {InstanceId} failed", instance.Id);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RoundAsync(HostedInstance instance, Func<MeasuringTarget, CancellationToken, Task<ProbeResult>> measure,
        CancellationToken cancellationToken)
    {
        var started = time.GetUtcNow().UtcDateTime;
        var results = await MeasureAsync(instance, measure, cancellationToken);
        // No target of any instance answered since the round before this one and no instance was heard either: it is the line of this server
        // that is gone, which says nothing about the targets.
        var now = time.GetUtcNow().UtcDateTime;
        if (new DateTime(Interlocked.Read(ref _lastUp), DateTimeKind.Utc) < started - Interval
            && !instances.All.Any(i => i.HeardSince(now - HostedInstance.SnapshotStale)))
        {
            return;
        }

        instance.Add(results);
    }

    private async Task<IReadOnlyList<(Guid TargetId, DateTime At, ProbeResult Result)>> MeasureAsync(HostedInstance instance,
        Func<MeasuringTarget, CancellationToken, Task<ProbeResult>> measure, CancellationToken cancellationToken)
    {
        var targets = instance.Targets;
        var results = new System.Collections.Concurrent.ConcurrentBag<(Guid TargetId, DateTime At, ProbeResult Result)>();
        var parallel = Math.Max(MinPerInstance, MaxParallel / instances.All.Count);
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken },
            async (target, token) =>
            {
                var at = time.GetUtcNow().UtcDateTime;
                try
                {
                    var result = await measure(target, token);
                    results.Add((target.Id, at, result));
                    if (result.Outcome == ProbeOutcome.Up)
                    {
                        Interlocked.Exchange(ref _lastUp, time.GetUtcNow().UtcTicks);
                    }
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
/// secret. One file per day, kept 7 days. Lines are dropped rather than slowing a visitor down, and a file has a maximum size: the limit per
/// address does not bound what many addresses write together, and the disk is shared with the data of every instance.
/// </summary>
public sealed class AccessLog(StatusHostOptions options, TimeProvider time) : BackgroundService
{
    internal const int DaysKept = 7;
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite });

    private DateOnly? _full;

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

            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            try
            {
                // First and on its own: on a full disk this is what makes room.
                Directory.CreateDirectory(Folder);
                DeleteOld(today);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Tried again with the next lines.
            }

            try
            {
                await AppendAsync(today, batch, stoppingToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A full disk must not stop the pages.
            }
        }
    }

    private async Task AppendAsync(DateOnly today, List<string> lines, CancellationToken cancellationToken)
    {
        if (_full == today)
        {
            return;
        }

        var file = new FileInfo(Path.Combine(Folder, $"{today:yyyy-MM-dd}.log"));
        var room = options.AccessLogBytesPerDay - (file.Exists ? file.Length : 0);
        // Every line is ASCII: a time, an address, an id and a number.
        var fitting = lines.TakeWhile(line => (room -= line.Length + Environment.NewLine.Length) > 0).ToList();
        var full = fitting.Count < lines.Count;
        if (full)
        {
            fitting.Add("The log of this day is full; later requests are not in it.");
        }

        await File.AppendAllLinesAsync(file.FullName, fitting, cancellationToken);
        _full = full ? today : null;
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
