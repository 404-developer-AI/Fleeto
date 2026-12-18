namespace Fleeto.Core.Entities;

public enum EndpointRestartState
{
    /// <summary>Waits for its time.</summary>
    Planned,

    /// <summary>The workers wrote its job; the endpoint has not come back yet.</summary>
    Started,

    /// <summary>The endpoint restarted.</summary>
    Completed,

    /// <summary>It did not happen, or that is unknown (<see cref="EndpointRestart.Reason"/>). Stays visible until a user dismisses it or plans another.</summary>
    Failed,

    /// <summary>Cancelled by a user before its time, or a failed one that was dismissed.</summary>
    Cancelled
}

/// <summary>
/// A restart of one endpoint a user planned for a later time (0.9.0, Restart later). Web writes it and cancels it; at its time the workers
/// write the restart job (<see cref="JobType.Restart"/>) and point this at it, and fleeto-signer checks the user who planned it again before
/// it signs. At most one is open (<see cref="ClosedAt"/> empty) per endpoint. What was asked never changes: another time is another row.
/// </summary>
public class EndpointRestart
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid EndpointId { get; set; }
    public DateTime DueAt { get; set; }
    public Guid RequestedByUserId { get; set; }
    public string RequestedByName { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public EndpointRestartState State { get; set; } = EndpointRestartState.Planned;

    /// <summary>The job the workers wrote at its time.</summary>
    public Guid? JobId { get; set; }

    /// <summary>Why it did not happen.</summary>
    public string? Reason { get; set; }

    /// <summary>When it completed or was cancelled or dismissed; a closed one stays closed.</summary>
    public DateTime? ClosedAt { get; set; }
}
