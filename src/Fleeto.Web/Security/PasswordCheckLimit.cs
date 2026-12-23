using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Fleeto.Infrastructure.Security;

namespace Fleeto.Web.Security;

/// <summary>
/// The limits on password checks of the sign-in form over all callers together (0.9.1). A check takes 46 MiB and a processor for its whole
/// duration, on purpose, and the limit per address does not bound the total: a caller with an IPv6 /48 has 65,536 networks of its own.
/// So at most half the processors check a password at the same time, the others wait a few seconds for their turn, and the networks of
/// one IPv6 /48 share a limit. One web container serves an instance, so limits in memory are enough.
/// </summary>
public sealed class PasswordCheckLimit : IDisposable
{
    /// <summary>Sign-ins with a password from one IPv6 /48 per <see cref="AuthRateLimit.Window"/>; each /64 in it also has its own limit.</summary>
    public const int AttemptsPerSite = 100;

    /// <summary>Checks that may wait for their turn; more are told at once to try again.</summary>
    public const int MaxWaiting = 200;

    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    /// <summary>Half the processors, so pages, circuits and the public API always have the other half.</summary>
    public static int MaxAtOnce { get; } = Math.Max(1, Environment.ProcessorCount / 2);

    private readonly SemaphoreSlim _turns = new(MaxAtOnce, MaxAtOnce);
    private readonly PartitionedRateLimiter<string> _perSite = PartitionedRateLimiter.Create<string, string>(site =>
        RateLimitPartition.GetFixedWindowLimiter(site,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = AttemptsPerSite, Window = AuthRateLimit.Window, QueueLimit = 0 }));
    private int _waiting;

    /// <summary>Whether the IPv6 /48 of the caller has attempts left. An IPv4 address has only its own limit.</summary>
    public bool TryCount(IPAddress? address)
    {
        if (address is null || IpNetworks.Normalize(address).AddressFamily != AddressFamily.InterNetworkV6)
        {
            return true;
        }

        using var lease = _perSite.AttemptAcquire(IpNetworks.Format(IpNetworks.LineNetwork(address)));
        return lease.IsAcquired;
    }

    /// <summary>Waits for a turn to check a password; dispose the result right after the check. Null when it takes too long.</summary>
    public async Task<IDisposable?> EnterAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _waiting) > MaxWaiting)
        {
            Interlocked.Decrement(ref _waiting);
            return null;
        }

        try
        {
            return await _turns.WaitAsync(MaxWait, cancellationToken) ? new Turn(_turns) : null;
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    public void Dispose()
    {
        _perSite.Dispose();
        _turns.Dispose();
    }

    private sealed class Turn(SemaphoreSlim turns) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                turns.Release();
            }
        }
    }
}
