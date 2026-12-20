using Fleeto.Core.Domain;

namespace Fleeto.Core.Entities;

public enum StatusPageLanguage
{
    English,
    Dutch,
    French
}

/// <summary>
/// A public status page (0.9.0, STATUS-PAGES.md): one per client, and one general page of the instance without a client. Only a page with
/// <see cref="PublishedAt"/> reaches the status host. A deleted page keeps its row, because the history of its components is kept for good.
/// </summary>
public class StatusPage
{
    public const int MaxTitleLength = 120;

    public Guid Id { get; set; }

    /// <summary>Null for the general page, which only a user with every client sees.</summary>
    public Guid? ClientId { get; set; }

    public string Title { get; set; } = string.Empty;
    public StatusPageLanguage Language { get; set; } = StatusPageLanguage.English;

    /// <summary>IANA name; the days of the history follow it.</summary>
    public string TimeZone { get; set; } = "Europe/Brussels";

    /// <summary>The secret last part of the address, empty for the general page. Never in a log or the audit log.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// How the components are arranged, as the JSON of <c>PageLayout</c> in Fleeto.StatusPages; null for one list. It can name a component
    /// that is gone, and a new one can be missing: whoever reads it fits it to the components there are.
    /// </summary>
    public string? Layout { get; set; }

    /// <summary>Null while the page is a draft.</summary>
    public DateTime? PublishedAt { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// <summary>A service on a page, under a name the user chose. Taking it off the page sets <see cref="RemovedAt"/>; its history stays.</summary>
public class StatusComponent
{
    public const int MaxNameLength = 80;

    public Guid Id { get; set; }
    public Guid StatusPageId { get; set; }
    public Guid? ClientId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Position { get; set; }
    public ComponentDownRule DownRule { get; set; } = ComponentDownRule.AnySource;

    /// <summary>The history starts here: a page never shows uptime from before somebody decided to publish it.</summary>
    public DateTime AddedAt { get; set; }

    public DateTime? RemovedAt { get; set; }
}

/// <summary>An endpoint, or one check of it, behind a component. Gone when the endpoint moves to another client or is deleted.</summary>
public class StatusComponentEndpoint
{
    public Guid Id { get; set; }
    public Guid StatusComponentId { get; set; }

    /// <summary>The client of the endpoint, also on the general page.</summary>
    public Guid ClientId { get; set; }

    public Guid EndpointId { get; set; }

    /// <summary>Null for the endpoint as a whole: its offline state.</summary>
    public Guid? CheckDefinitionId { get; set; }
}

public enum StatusTargetKind
{
    Http,
    Tcp,
    Ping
}

/// <summary>A web site, port or address the workers and the status host measure from outside.</summary>
public class StatusTarget
{
    public const int MaxAddressLength = 2000;

    public Guid Id { get; set; }
    public Guid StatusComponentId { get; set; }
    public Guid? ClientId { get; set; }
    public StatusTargetKind Kind { get; set; }
    public string Address { get; set; } = string.Empty;
    public int? Port { get; set; }
}

/// <summary>From where a target is measured.</summary>
public enum StatusTargetPlace
{
    Instance,
    StatusHost
}

/// <summary>
/// A period in which one place measured a target with one result, so a target takes a few rows and not one per minute. Written by the workers,
/// kept as long as <see cref="StatusPeriod"/>.
/// </summary>
public class StatusTargetPeriod
{
    public long Id { get; set; }
    public Guid StatusTargetId { get; set; }
    public Guid? ClientId { get; set; }
    public StatusTargetPlace Place { get; set; }
    public bool Up { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime LastMeasuredAt { get; set; }

    /// <summary>The first failed measurement after a working one. A second one makes it downtime; a working one clears it.</summary>
    public DateTime? FailedAt { get; set; }

    /// <summary>Of the last measurement.</summary>
    public int? StatusCode { get; set; }

    public int? ResponseMilliseconds { get; set; }
    public DateTime? CertificateExpiresAt { get; set; }
}

/// <summary>
/// A period in which a component had one status, written by the workers. Time that was not measured has no period. Kept while buffered
/// results can still change it, after that only <see cref="StatusComponentDay"/> remains.
/// </summary>
public class StatusPeriod
{
    public long Id { get; set; }
    public Guid StatusComponentId { get; set; }
    public Guid? ClientId { get; set; }
    public ServiceStatus Status { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

/// <summary>Seconds per status of a component on one day in the time zone of its page. Kept for good; holds no personal data.</summary>
public class StatusComponentDay
{
    public Guid StatusComponentId { get; set; }
    public DateOnly Day { get; set; }
    public Guid? ClientId { get; set; }
    public int Working { get; set; }
    public int Degraded { get; set; }
    public int Down { get; set; }
    public int Maintenance { get; set; }
}

public enum StatusEventKind
{
    Incident,
    Maintenance
}

/// <summary>An incident or planned maintenance on a page, opened by Fleeto or written by a user.</summary>
public class StatusEvent
{
    public const int MaxTitleLength = 120;
    public const int MaxCommentLength = 1000;

    public Guid Id { get; set; }
    public Guid StatusPageId { get; set; }
    public Guid? ClientId { get; set; }

    /// <summary>The component of an incident Fleeto opened; null when it is about the page as a whole.</summary>
    public Guid? StatusComponentId { get; set; }

    public StatusEventKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;
    public DateTime StartsAt { get; set; }

    /// <summary>The planned end of maintenance, or when an incident ended; null while an incident lasts.</summary>
    public DateTime? EndsAt { get; set; }

    /// <summary>Null when Fleeto opened it from the measurements.</summary>
    public Guid? CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Marked as a measurement error: off the public page, and its time counts neither as up nor as down.</summary>
    public DateTime? CorrectedAt { get; set; }

    /// <summary>Null when Fleeto settled an incident it had opened itself with results that arrived later.</summary>
    public Guid? CorrectedByUserId { get; set; }
    public string? CorrectionComment { get; set; }
}

/// <summary>A public text of an incident or maintenance. Plain text.</summary>
public class StatusEventText
{
    public const int MaxTextLength = 2000;

    public Guid Id { get; set; }
    public Guid StatusEventId { get; set; }
    public Guid? ClientId { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTime WrittenAt { get; set; }
    public Guid WrittenByUserId { get; set; }
}

/// <summary>
/// The ed25519 key that signs the messages to the status host, never anything for an endpoint. The private key is encrypted under its own
/// data key and readable by the workers only.
/// </summary>
public class StatusSigningKey
{
    /// <summary>First 16 hex characters of the SHA-256 of the public key.</summary>
    public string Id { get; set; } = string.Empty;

    public byte[] PublicKey { get; set; } = [];
    public byte[] EncryptedPrivateKey { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime? RetiredAt { get; set; }
}
