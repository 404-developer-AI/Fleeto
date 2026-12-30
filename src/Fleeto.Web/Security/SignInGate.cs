using System.Security.Cryptography;
using System.Text;

namespace Fleeto.Web.Security;

/// <summary>
/// Lets the attempts on one account go one at a time (0.9.0). Identity counts a failure by reading the count and writing it back, so
/// attempts that run together were all checked before the lockout took effect, and most were never counted. Behind this gate every
/// attempt sees the result of the one before it: the sixth wrong password or code finds the account locked. One web container serves an
/// instance, so a gate in memory is enough. What waits per account is bounded, so a flood on one account cannot pile up requests.
/// An address without a password to check goes through a gate of its own (0.9.1), so attempts that run together take as long for every address.
/// </summary>
public sealed class SignInGate
{
    /// <summary>Attempts on one account that may run or wait at the same time; more are refused as a failed attempt.</summary>
    public const int MaxPerAccount = 10;

    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// The gate of an address no local account has. The key is new with every start, so nobody can choose an address that shares the gate of an
    /// account.
    /// </summary>
    public Guid KeyOf(string normalizedEmail) => new(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(normalizedEmail)).AsSpan(0, 16));

    /// <summary>
    /// Waits for the turn of this attempt; dispose the result when it ends. Null when too many attempts on the account wait already.
    /// The caller reads the user after it got its turn, never before.
    /// </summary>
    public async Task<IDisposable?> EnterAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        Entry? entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(userId, out entry))
            {
                _entries[userId] = entry = new Entry();
            }

            if (entry.Count >= MaxPerAccount)
            {
                return null;
            }

            entry.Count++;
        }

        try
        {
            await entry.Turn.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(userId, entry);
            throw;
        }

        return new Lease(this, userId, entry);
    }

    /// <summary>Accounts with an attempt that runs or waits.</summary>
    internal int Count
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    private void Leave(Guid userId, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Count == 0)
            {
                _entries.Remove(userId);
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public int Count { get; set; }
    }

    private sealed class Lease(SignInGate gate, Guid userId, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                entry.Turn.Release();
                gate.Leave(userId, entry);
            }
        }
    }
}
