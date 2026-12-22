namespace Fleeto.StatusHost;

/// <summary>
/// Bounds how many messages are held in memory at the same time. A body is read before its signature can be judged, so without this
/// anybody who knows the id of a linked instance could fill the memory all instances share. One per instance and sender: an instance sends
/// one message at a time, and somebody else cannot keep it out from another address until all places are taken.
/// </summary>
public sealed class MessageSlots
{
    internal const int Total = 4;

    /// <summary>The largest message fits in this on a line of 2.5 Mbit/s.</summary>
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(60);

    private readonly HashSet<(Guid InstanceId, string Sender)> _held = [];

    /// <summary>A place to give back, or null when there is none.</summary>
    public IDisposable? TryTake(Guid instanceId, string sender)
    {
        lock (_held)
        {
            return _held.Count < Total && _held.Add((instanceId, sender)) ? new Slot(this, (instanceId, sender)) : null;
        }
    }

    private sealed class Slot(MessageSlots slots, (Guid, string) key) : IDisposable
    {
        private bool _returned;

        public void Dispose()
        {
            lock (slots._held)
            {
                if (!_returned)
                {
                    _returned = true;
                    slots._held.Remove(key);
                }
            }
        }
    }
}
