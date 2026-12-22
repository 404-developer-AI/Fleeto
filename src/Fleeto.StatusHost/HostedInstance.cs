using System.Text;
using Fleeto.StatusPages;

namespace Fleeto.StatusHost;

/// <summary>A page as it is sent to a visitor: made before anybody asks for it.</summary>
public sealed record ServedPage(Guid Id, byte[] Html, string ContentSecurityPolicy, byte[]? Logo, string? LogoType);

public sealed record Accepted(int StatusCode, StatusAnswer? Answer = null, string? Reason = null);

/// <summary>
/// One instance on the status host: judges its messages, keeps its pages and its measurements. Nothing of one instance is ever reachable
/// through another: its own lock, its own folder, its own domains.
/// </summary>
public sealed class HostedInstance
{
    /// <summary>Snapshots come every minute; after this long without one nobody knows the status any more.</summary>
    internal static readonly TimeSpan SnapshotStale = TimeSpan.FromMinutes(3);

    /// <summary>Without a valid message for this long the pages close and the data is removed. The instance can send everything again.</summary>
    internal static readonly TimeSpan Abandoned = TimeSpan.FromDays(30);

    internal static readonly TimeSpan MeasurementsKept = TimeSpan.FromDays(7);

    /// <summary>
    /// While the instance does not collect its measurements, equal ones are kept once in <see cref="ThinnedInterval"/>, so 7 days of 200
    /// targets stay small.
    /// </summary>
    internal static readonly TimeSpan ThinAfter = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan ThinnedInterval = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private readonly LinkedInstance _linked;
    private readonly string _fqdn;
    private readonly HashSet<string> _domains;
    private readonly InstanceFiles _files;
    private readonly TimeProvider _time;
    private readonly List<Measurement> _measurements;
    private readonly Dictionary<Guid, Measurement> _lastKept = [];
    private InstanceData _data;
    private long _lastMeasurement;
    private volatile IReadOnlyDictionary<(string Host, string Path), ServedPage> _served = new Dictionary<(string, string), ServedPage>();
    private (DateTime? Snapshot, PageNotice Notice, DateTime Minute) _rendered;

    /// <param name="linked">What the link line said.</param>
    /// <param name="fqdn">The name of this status host.</param>
    /// <param name="files">Where the data of the instance is kept.</param>
    /// <param name="time">The clock.</param>
    public HostedInstance(LinkedInstance linked, string fqdn, InstanceFiles files, TimeProvider time)
    {
        _linked = linked;
        _fqdn = fqdn;
        _domains = new HashSet<string>(linked.Domains, StringComparer.Ordinal);
        _files = files;
        _time = time;
        _data = files.LoadData();
        _measurements = files.LoadMeasurements();
        // The numbers start at the clock, so they keep rising after a restart with nothing waiting and after a new installation. The instance
        // names the last number it stored, and everything up to it is dropped.
        _lastMeasurement = Math.Max(time.GetUtcNow().ToUnixTimeMilliseconds(), _measurements.Count == 0 ? 0 : _measurements.Max(m => m.Id));
        Render(force: true);
    }

    public Guid Id => _linked.InstanceId;

    public IReadOnlyCollection<string> Domains => _domains;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The page at an address of this instance, or null. Reads what was made before; it never makes a page.</summary>
    public ServedPage? Find(string host, string path) => _served.GetValueOrDefault((host, path));

    public IReadOnlyList<MeasuringTarget> Targets
    {
        get
        {
            lock (_lock)
            {
                return _data.Targets;
            }
        }
    }

    /// <summary>Whether a valid message of the instance arrived since then, so this server was reachable.</summary>
    public bool HeardSince(DateTime moment)
    {
        lock (_lock)
        {
            return _data.LastAccepted is { } last && last >= moment;
        }
    }

    /// <summary>Judges and applies one message. The signature is verified before anything in the body is read.</summary>
    public Accepted Accept(byte[] body, byte[] signature, string version)
    {
        byte[] key;
        lock (_lock)
        {
            key = CurrentKey();
        }

        // Outside the lock: anybody can send a large body, and judging it must not hold up the pages and measurements of the instance.
        var valid = StatusProtocol.Verify(key, body, signature);
        lock (_lock)
        {
            // Judged with a key that was replaced in the meantime does not count.
            if (!valid || !key.AsSpan().SequenceEqual(CurrentKey()))
            {
                return new Accepted(StatusCodes.Status401Unauthorized, Reason: "The signature is not valid.");
            }

            if (StatusProtocol.Deserialize<StatusMessage>(body) is not { } message)
            {
                return new Accepted(StatusCodes.Status400BadRequest, Reason: "The message cannot be read.");
            }

            var now = Now;
            if (StatusMessageRules.Refuse(message, Id, _fqdn, _domains, _data.LastAccepted, now) is { } reason)
            {
                return new Accepted(StatusCodes.Status400BadRequest, Reason: reason);
            }

            var missing = new List<Guid>();
            var next = _data with { LastAccepted = message.SentAt };
            switch (message.Kind)
            {
                case StatusMessageKind.Snapshot:
                    next = next with
                    {
                        LastSnapshot = message.SentAt,
                        UpdateStarted = null,
                        UpdateEnded = null,
                        Targets = message.Targets,
                        Pages = Merge(message.Pages, missing)
                    };
                    break;
                case StatusMessageKind.UpdateStarted:
                    next = next with { UpdateStarted = message.SentAt, UpdateEnded = null };
                    break;
                case StatusMessageKind.UpdateEnded:
                    next = next with { UpdateStarted = null, UpdateEnded = next.UpdateStarted is null ? null : message.SentAt };
                    break;
                case StatusMessageKind.KeyChanged:
                    next = next with { NextPublicKey = message.NextPublicKey, ReplacedPublicKey = _linked.PublicKey };
                    break;
                case StatusMessageKind.Withdrawn:
                    // Only takes away: nothing new is shown or measured, and the pages that stay keep saying that the monitoring is interrupted.
                    var staying = message.Pages.ToDictionary(p => p.Id);
                    var measured = message.Targets.Select(t => t.Id).ToHashSet();
                    next = next with
                    {
                        Pages = [.. next.Pages.Where(p => staying.ContainsKey(p.Id)).Select(p => p with { Host = staying[p.Id].Host, Path = staying[p.Id].Path })],
                        Targets = [.. next.Targets.Where(t => measured.Contains(t.Id))]
                    };
                    break;
                case StatusMessageKind.Removed:
                    next = new InstanceData
                    {
                        LastAccepted = message.SentAt, NextPublicKey = next.NextPublicKey, ReplacedPublicKey = next.ReplacedPublicKey
                    };
                    break;
            }

            // Durable first: a message takes effect only once its time is kept, so it can never be accepted twice.
            _files.SaveData(next);
            _data = next;
            // A status host that was installed again counts from 1: a number it never gave says nothing about what is stored.
            if (message.Kind == StatusMessageKind.Snapshot && message.StoredMeasurement <= _lastMeasurement)
            {
                Drop(message.StoredMeasurement);
            }
            else if (message.Kind == StatusMessageKind.Removed)
            {
                Drop(long.MaxValue);
            }

            Render(force: true);
            return new Accepted(StatusCodes.Status200OK, new StatusAnswer
            {
                Version = version,
                Formats = [StatusProtocol.Format],
                MissingPages = missing,
                Measurements = message.Kind == StatusMessageKind.Snapshot ? [.. _measurements.Take(StatusProtocol.MaxMeasurements)] : []
            });
        }
    }

    /// <summary>Keeps what was measured until the instance says it has stored it.</summary>
    public void Add(IEnumerable<(Guid TargetId, DateTime At, ProbeResult Result)> results)
    {
        lock (_lock)
        {
            var known = _data.Targets.Select(t => t.Id).ToHashSet();
            var added = new List<Measurement>();
            var waiting = _measurements.Count > 0 && Now - _measurements[0].MeasuredAt > ThinAfter;
            foreach (var (targetId, at, result) in results)
            {
                // A refused address says nothing about the service.
                if (result.Outcome == ProbeOutcome.Refused || !known.Contains(targetId))
                {
                    continue;
                }

                var up = result.Outcome == ProbeOutcome.Up;
                if (waiting && _lastKept.TryGetValue(targetId, out var last) && last.Up == up && at - last.MeasuredAt < ThinnedInterval)
                {
                    continue;
                }

                var measurement = new Measurement
                {
                    Id = ++_lastMeasurement,
                    TargetId = targetId,
                    MeasuredAt = at,
                    Up = up,
                    StatusCode = result.StatusCode,
                    ResponseMilliseconds = result.ResponseMilliseconds,
                    CertificateExpiresAt = result.CertificateExpiresAt
                };
                _lastKept[targetId] = measurement;
                added.Add(measurement);
            }

            _measurements.AddRange(added);
            if (added.Count > 0)
            {
                _files.AppendMeasurements(added);
            }
        }
    }

    /// <summary>Every few seconds: shows in time that the snapshots stopped, and removes what is too old.</summary>
    public void Tick()
    {
        lock (_lock)
        {
            var now = Now;
            if (_data.LastAccepted is { } last && now - last > Abandoned && (_data.Pages.Count > 0 || _data.Targets.Count > 0))
            {
                var emptied = _data with { Pages = [], Targets = [], LastSnapshot = null, UpdateStarted = null, UpdateEnded = null };
                _files.SaveData(emptied);
                _data = emptied;
                Drop(long.MaxValue);
                Render(force: true);
                return;
            }

            if (_measurements.Count > 0 && now - _measurements[0].MeasuredAt > MeasurementsKept + TimeSpan.FromHours(1))
            {
                _measurements.RemoveAll(m => now - m.MeasuredAt > MeasurementsKept);
                _files.ReplaceMeasurements(_measurements);
            }

            Render(force: false);
        }
    }

    internal static PageNotice NoticeOf(InstanceData data, DateTime now)
    {
        if (data.UpdateStarted is { } started)
        {
            return now - started <= StatusProtocol.MaxAnnouncedUpdate ? PageNotice.Updating : PageNotice.Interrupted;
        }

        // The update is over and the first snapshot of the new version is on its way.
        if (data.UpdateEnded is { } ended && now - ended <= SnapshotStale)
        {
            return PageNotice.Updating;
        }

        return data.LastSnapshot is { } snapshot && now - snapshot <= SnapshotStale ? PageNotice.None : PageNotice.Interrupted;
    }

    /// <summary>
    /// The pages of the message and nothing else. A page whose new content is not in the message keeps showing the content that is here, under
    /// its new address, until the instance sends it.
    /// </summary>
    private List<StoredPage> Merge(IReadOnlyList<PageEntry> entries, List<Guid> missing)
    {
        var stored = _data.Pages.ToDictionary(p => p.Id);
        var pages = new List<StoredPage>();
        foreach (var entry in entries)
        {
            if (entry.Content is { } content)
            {
                pages.Add(new StoredPage(entry.Id, entry.Host, entry.Path, entry.Hash, content));
                continue;
            }

            var known = stored.GetValueOrDefault(entry.Id);
            if (known is null || known.Hash != entry.Hash)
            {
                missing.Add(entry.Id);
            }

            if (known is not null)
            {
                pages.Add(known with { Host = entry.Host, Path = entry.Path });
            }
        }

        return pages;
    }

    private byte[] CurrentKey() =>
        Convert.FromBase64String(_data.NextPublicKey is { } next && _data.ReplacedPublicKey == _linked.PublicKey ? next : _linked.PublicKey);

    private void Drop(long upTo)
    {
        if (_measurements.RemoveAll(m => m.Id <= upTo) > 0)
        {
            _files.ReplaceMeasurements(_measurements);
        }
    }

    private void Render(bool force)
    {
        var now = Now;
        var notice = NoticeOf(_data, now);
        var key = (_data.LastSnapshot, notice, new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc));
        if (!force && key == _rendered)
        {
            return;
        }

        var served = new Dictionary<(string, string), ServedPage>();
        foreach (var page in _data.Pages)
        {
            if (StatusProtocol.Deserialize<PageContent>(Encoding.UTF8.GetBytes(page.Content)) is not { } content
                || StatusMessageRules.RefuseContent(content) is not null)
            {
                continue;
            }

            var logo = content.Look.Logo;
            var source = logo is null ? null : page.Path.Length == 0 ? "/logo" : $"/{page.Path}/logo";
            var html = PageRenderer.Render(content, _data.LastSnapshot ?? now, notice, source, now);
            served[(page.Host, page.Path)] = new ServedPage(page.Id, Encoding.UTF8.GetBytes(html.Html),
                $"default-src 'none'; style-src '{html.StyleHash}'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
                logo is null ? null : Convert.FromBase64String(logo), logo is null ? null : StatusMessageRules.LogoType(logo));
        }

        _served = served;
        _rendered = key;
    }
}
