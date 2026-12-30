namespace Fleeto.StatusHost;

/// <summary>
/// Bounds how many messages are held in memory at the same time. A body is read before its signature can be judged, so without this
/// anybody who knows the id of a linked instance could fill the memory all instances share. The network an instance sent its last accepted
/// message from has places of its own, so somebody who only knows ids never keeps out an instance that is already sending; from any other
/// network an instance gets one place, so one known id leaves room for the others.
/// </summary>
public sealed class MessageSlots
{
    /// <summary>Places for the networks instances really send from.</summary>
    internal const int Known = 3;

    /// <summary>Places for every other sender together: a new instance, one that moved, or somebody else.</summary>
    internal const int Other = 2;

    /// <summary>The largest message fits in this on a line of 2.5 Mbit/s.</summary>
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(60);

    private readonly HashSet<Guid> _known = [];
    private readonly HashSet<Guid> _other = [];
    private readonly Dictionary<Guid, string> _senders = [];

    /// <summary>A place to give back, or null when there is none.</summary>
    public IDisposable? TryTake(Guid instanceId, string sender)
    {
        lock (_senders)
        {
            var isKnown = _senders.TryGetValue(instanceId, out var known) && known == sender;
            var held = isKnown ? _known : _other;
            return held.Count < (isKnown ? Known : Other) && held.Add(instanceId) ? new Slot(this, held, instanceId) : null;
        }
    }

    /// <summary>A message of the instance was accepted from this network. Only for an instance that is linked, so this stays small.</summary>
    public void Accepted(Guid instanceId, string sender)
    {
        lock (_senders)
        {
            _senders[instanceId] = sender;
        }
    }

    private sealed class Slot(MessageSlots slots, HashSet<Guid> held, Guid instanceId) : IDisposable
    {
        private bool _returned;

        public void Dispose()
        {
            lock (slots._senders)
            {
                if (!_returned)
                {
                    _returned = true;
                    held.Remove(instanceId);
                }
            }
        }
    }
}
