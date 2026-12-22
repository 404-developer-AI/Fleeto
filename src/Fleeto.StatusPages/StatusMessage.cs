namespace Fleeto.StatusPages;

/// <summary>What a message from an instance to the status host is for.</summary>
public enum StatusMessageKind
{
    Snapshot,
    UpdateStarted,
    UpdateEnded,
    KeyChanged,
    Removed,

    /// <summary>
    /// Without a valid license, when a user took a page offline, deleted it or renewed its address. Understood by a status host from 0.1.4.
    /// </summary>
    Withdrawn,
}

public enum ComponentStatus
{
    Working,
    Degraded,
    Down,
    Maintenance,
}

public enum PageLanguage
{
    English,
    Dutch,
    French,
}

public enum TargetKind
{
    Http,
    Tcp,
    Ping,
}

public enum PageEventKind
{
    Incident,
    Maintenance,
}

/// <summary>One signed message. Which lists and fields are used depends on <see cref="Kind"/>.</summary>
public sealed record StatusMessage
{
    public required int Format { get; init; }
    public required Guid InstanceId { get; init; }

    /// <summary>In UTC. A message that is not newer than the last one accepted is refused, so this is also the replay protection.</summary>
    public required DateTime SentAt { get; init; }

    public required StatusMessageKind Kind { get; init; }

    /// <summary>
    /// The name of the status host the message is for. Another one refuses it, so a status host cannot pass a message on to the next. Null from
    /// a Fleeto older than 0.9.1; ignored by a status host older than 0.1.4.
    /// </summary>
    public string? Recipient { get; init; }

    /// <summary>
    /// Snapshot: every page of the instance. A page that is not listed is removed from the status host. Withdrawn: the pages that stay, with
    /// their address and never with content.
    /// </summary>
    public IReadOnlyList<PageEntry> Pages { get; init; } = [];

    /// <summary>Snapshot: everything the status host measures for the instance. Withdrawn: what it goes on measuring of that.</summary>
    public IReadOnlyList<MeasuringTarget> Targets { get; init; } = [];

    /// <summary>Snapshot: the last measurement the instance has stored; the status host drops everything up to it.</summary>
    public long StoredMeasurement { get; init; }

    /// <summary>Key changed: the next public key in base64, in a message signed with the current key.</summary>
    public string? NextPublicKey { get; init; }
}

/// <summary>A page: where it is served, and the hash of its content.</summary>
public sealed record PageEntry
{
    public required Guid Id { get; init; }

    public required string Host { get; init; }

    /// <summary>Empty for the general page, otherwise the secret last part of the address. Never written to a log.</summary>
    public required string Path { get; init; }

    /// <summary>SHA-256 of <see cref="Content"/> in lower-case hex.</summary>
    public required string Hash { get; init; }

    /// <summary>
    /// The <see cref="PageContent"/> as JSON text, only when it changed or the status host misses it. Text, so the hash covers the exact
    /// bytes, also when a newer Fleeto adds fields this status host does not know.
    /// </summary>
    public string? Content { get; init; }
}

public sealed record PageContent
{
    public required PageLanguage Language { get; init; }

    /// <summary>IANA name. Every time and every day on the page is in this time zone.</summary>
    public required string TimeZone { get; init; }

    public required string Title { get; init; }
    public required PageLook Look { get; init; }
    public required IReadOnlyList<PageComponent> Components { get; init; }
    public IReadOnlyList<PageEvent> Events { get; init; } = [];

    /// <summary>Null for one list of components. Ignored by a status host older than 0.1.3.</summary>
    public PageLayout? Layout { get; init; }
}

/// <summary>The name, logo and accent color of the customer.</summary>
public sealed record PageLook
{
    public required string Name { get; init; }

    /// <summary><c>#rrggbb</c>.</summary>
    public required string Accent { get; init; }

    /// <summary>PNG or JPEG in base64, encoded again by the instance.</summary>
    public string? Logo { get; init; }
}

public sealed record PageComponent
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required ComponentStatus Status { get; init; }

    /// <summary>
    /// Null while the component is measured. Otherwise when it last was, in UTC: <see cref="Status"/> is then the last known status and is
    /// never shown as the current one.
    /// </summary>
    public DateTime? LastMeasuredAt { get; init; }

    /// <summary>The days since the component was added, oldest first, at most 90.</summary>
    public required IReadOnlyList<ComponentDay> Days { get; init; }

    /// <summary>Over <see cref="Days"/>, calculated by the instance; null while nothing was measured.</summary>
    public decimal? UptimePercent { get; init; }
}

/// <summary>Seconds of one day per status. Time that was not measured is in none of them.</summary>
public sealed record ComponentDay
{
    public required DateOnly Day { get; init; }
    public int Working { get; init; }
    public int Degraded { get; init; }
    public int Down { get; init; }
    public int Maintenance { get; init; }
}

public sealed record PageEvent
{
    public required Guid Id { get; init; }
    public required PageEventKind Kind { get; init; }
    public required string Title { get; init; }
    public required DateTime StartsAt { get; init; }
    public DateTime? EndsAt { get; init; }
    public IReadOnlyList<PageEventText> Texts { get; init; } = [];
}

public sealed record PageEventText
{
    public required DateTime At { get; init; }
    public required string Text { get; init; }
}

public sealed record MeasuringTarget
{
    public required Guid Id { get; init; }
    public required TargetKind Kind { get; init; }

    /// <summary>The URL for <see cref="TargetKind.Http"/>, otherwise a host name or address.</summary>
    public required string Address { get; init; }

    /// <summary>Only for <see cref="TargetKind.Tcp"/>.</summary>
    public int? Port { get; init; }
}

/// <summary>What the status host answers. Untrusted input for the instance.</summary>
public sealed record StatusAnswer
{
    public required string Version { get; init; }
    public required IReadOnlyList<int> Formats { get; init; }
    public IReadOnlyList<Guid> MissingPages { get; init; } = [];
    public IReadOnlyList<Measurement> Measurements { get; init; } = [];
}

/// <summary>One measurement of the status host: never a header or a body.</summary>
public sealed record Measurement
{
    public required long Id { get; init; }
    public required Guid TargetId { get; init; }
    public required DateTime MeasuredAt { get; init; }
    public required bool Up { get; init; }
    public int? StatusCode { get; init; }
    public int? ResponseMilliseconds { get; init; }
    public DateTime? CertificateExpiresAt { get; init; }
}
