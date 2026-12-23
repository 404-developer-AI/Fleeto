using System.Net;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Security;

namespace Fleeto.Web.Security;

/// <summary>
/// Writes the failed attempts of callers who are not signed in to the audit log, up to a number per period (0.9.1). The audit log is
/// append-only and nothing removes its entries, so without a limit anybody with enough addresses could fill the disk with them. What comes
/// above the limit is counted, and one entry says how many attempts were left out and from how many addresses. Every account
/// has a limit of its own, so attempts on accounts that do not exist never hide those on one that does. The security monitor counts every
/// attempt either way (<see cref="SignInSecurity"/>).
/// </summary>
public sealed class FailedAttemptAudit : BackgroundService
{
    public static readonly TimeSpan Period = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Entries per period for one account or API key. Above what the security monitor needs of the audit log to see an attack on an
    /// account (<see cref="Core.Domain.SecurityRules.AccountAttackAttempts"/>).
    /// </summary>
    public const int PerAccount = 30;

    /// <summary>Entries per period and way to sign in for everything that names no account of the instance.</summary>
    public const int Unknown = 100;

    /// <summary>Addresses counted apart for the entry about what was left out.</summary>
    private const int MaxAddresses = 10_000;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly IAuditLog _audit;
    private readonly TimeProvider _time;
    private readonly ILogger<FailedAttemptAudit> _logger;
    private readonly Dictionary<string, Count> _counts = new(StringComparer.Ordinal);

    public FailedAttemptAudit(IAuditLog audit, TimeProvider time, ILogger<FailedAttemptAudit> logger)
    {
        _audit = audit;
        _time = time;
        _logger = logger;
    }

    /// <summary>A failed attempt on an account of the instance, or with an API key it knows. The actor of the entry says which.</summary>
    public Task WriteForAccountAsync(AuditRecord record, CancellationToken cancellationToken = default) =>
        WriteAsync($"{record.TargetType} {record.TargetId}", PerAccount, record, cancellationToken);

    /// <summary>A failed attempt that names no account of the instance.</summary>
    /// <param name="route">The way to sign in, a fixed name.</param>
    public Task WriteForUnknownAsync(string route, AuditRecord record, CancellationToken cancellationToken = default) =>
        WriteAsync("unknown " + route, Unknown, record, cancellationToken);

    private async Task WriteAsync(string key, int limit, AuditRecord record, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        Count? ended = null;
        lock (_counts)
        {
            if (!_counts.TryGetValue(key, out var count) || now - count.Since >= Period)
            {
                ended = count;
                _counts[key] = count = new Count(now, record);
            }

            if (++count.Attempts > limit)
            {
                count.LeaveOut(record.IpAddress);
                return;
            }
        }

        if (ended is not null)
        {
            await WriteLeftOutAsync(ended, now);
        }

        await _audit.WriteAsync(record, cancellationToken);
    }

    /// <summary>Writes the entries about what was left out, of the periods that ended or, when the application stops, of all.</summary>
    public async Task FlushAsync(bool all = false)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        List<Count> ended;
        lock (_counts)
        {
            var keys = _counts.Where(c => all || now - c.Value.Since >= Period).Select(c => c.Key).ToList();
            ended = keys.ConvertAll(k => _counts[k]);
            keys.ForEach(k => _counts.Remove(k));
        }

        foreach (var count in ended)
        {
            await WriteLeftOutAsync(count, now);
        }
    }

    private async Task WriteLeftOutAsync(Count count, DateTime now)
    {
        if (count.LeftOut == 0)
        {
            return;
        }

        var until = count.Since + Period < now ? count.Since + Period : now;
        try
        {
            // Without an address: it stands for many, and the security monitor must not count it as an attempt of one.
            await _audit.WriteAsync(count.First with
            {
                // The typed address of the first attempt says nothing about the others.
                ActorName = count.First.ActorId == "unknown" ? "unknown" : count.First.ActorName,
                IpAddress = null,
                Details = new
                {
                    Reason = "more failed attempts than the audit log holds one by one",
                    NotRecorded = count.LeftOut,
                    Addresses = count.Addresses.Count,
                    count.Since,
                    Until = until
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The audit entry about {LeftOut} failed attempts since {Since:u} could not be written", count.LeftOut, count.Since);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await FlushAsync();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await FlushAsync(all: true);
    }

    private sealed class Count(DateTime since, AuditRecord first)
    {
        public DateTime Since { get; } = since;
        public AuditRecord First { get; } = first;
        public int Attempts { get; set; }
        public int LeftOut { get; private set; }
        public HashSet<string> Addresses { get; } = new(StringComparer.Ordinal);

        public void LeaveOut(string? address)
        {
            LeftOut++;
            if (Addresses.Count < MaxAddresses && IPAddress.TryParse(address, out var parsed))
            {
                Addresses.Add(IpNetworks.Format(IpNetworks.AttackerNetwork(parsed)));
            }
        }
    }
}
