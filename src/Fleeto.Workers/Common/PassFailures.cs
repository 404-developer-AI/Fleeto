namespace Fleeto.Workers.Common;

/// <summary>
/// Tells one item an external product cannot handle apart from a product that is down (0.9.1), over the calls of one pass. A failure that
/// may pass belongs to the item until the next call fails as well: then going on would only wait for the same answer. The caller leaves an
/// item that failed alone for a while, so the next pass starts with the others.
/// </summary>
public sealed class PassFailures
{
    /// <summary>Failures in a row, for different items, that count as a product that does not answer.</summary>
    public const int InARow = 2;

    private int _inARow;
    private bool _answered;
    private bool _failed;

    /// <summary>The product answered, also when it refused the item.</summary>
    public void Answered()
    {
        _inARow = 0;
        _answered = true;
    }

    /// <summary>A call failed in a way that may pass.</summary>
    public void Failed()
    {
        _inARow++;
        _failed = true;
    }

    /// <summary>Records the outcome of one call.</summary>
    public void Record(bool ok, bool permanent)
    {
        if (ok || permanent)
        {
            Answered();
        }
        else
        {
            Failed();
        }
    }

    /// <summary>True when the pass must end here.</summary>
    public bool Stop => _inARow >= InARow;

    /// <summary>
    /// Counts the pass on the breaker of the product; a pass that made no call says nothing. Returns true when this pass opened it.
    /// </summary>
    public bool RecordOn(CircuitBreaker breaker)
    {
        if (Stop || (_failed && !_answered))
        {
            return breaker.RecordFailure();
        }

        if (_answered)
        {
            breaker.RecordSuccess();
        }

        return false;
    }
}
