using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Email;
using Fleeto.Infrastructure.Notifications;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Fleeto.Workers.Email;
using Fleeto.Workers.Hosting;
using Fleeto.Workers.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.Security;

/// <summary>
/// The security monitor (0.7.0, step 2, ARCHITECTURE.md §5): every minute it reads the signals of web and the gateway and the last
/// hour of the audit log, judges them with <see cref="SecurityRules"/>, and keeps the security incidents in step: a finding opens
/// one, a worse one escalates it, a repeat counts up, and one that stays away for the quiet period resolves it. A finding that asks
/// for it blocks the attacking network for an hour, then a day, then a week; never an allowed address, a reserved range, a network
/// a user signed in from or a managed endpoint connected from in the last 30 days. Every opened, escalated or resolved incident
/// goes to the notification channels that chose security incidents, in the same transaction, except an attack that is blocked
/// by itself and needs nobody (a scanner, enumeration, a flood): those are on the page, not in every inbox, because every server
/// on the internet is scanned all day. Of incidents about an address only the first of a kind in an hour go out one by one; one incident
/// stands for the rest.
/// </summary>
public sealed class SecurityMonitorService : WorkerLoop
{
    public const string CategoryOpened = "security_incident.opened";
    public const string CategoryEscalated = "security_incident.escalated";
    public const string CategoryResolved = "security_incident.resolved";

    /// <summary>Resolved incidents are kept this long.</summary>
    public static readonly TimeSpan ResolvedRetention = TimeSpan.FromDays(365);

    private static readonly TimeSpan PostureInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan TrustedInterval = TimeSpan.FromMinutes(10);

    /// <summary>Attacks that handle themselves once blocked: no notification, unless they could not be blocked.</summary>
    private static readonly HashSet<SecurityIncidentKind> Background =
    [
        SecurityIncidentKind.Scanner, SecurityIncidentKind.Enumeration, SecurityIncidentKind.RateLimitFlood, SecurityIncidentKind.AgentPortAttack
    ];

    /// <summary>
    /// Incidents about one address that anybody on the internet can cause without signing in, so their number has no natural limit: only
    /// the first of a kind in an hour are announced one by one, and one incident stands for the rest.
    /// </summary>
    private static readonly HashSet<SecurityIncidentKind> PerAddress =
    [
        .. Background, SecurityIncidentKind.BruteForce, SecurityIncidentKind.PasswordSpraying, SecurityIncidentKind.ApiKeyMisuse
    ];

    private static readonly string[] EventActions =
    [
        .. SecurityRules.PrivilegeChanges.Keys, AuditActions.LockedOut, AuditActions.JobBatchStarted, AuditActions.RemoteSessionRequested,
        AuditActions.SigningRefused
    ];

    private const string SignalsSql = """
        SELECT "Kind", "Network", "Subject" IS NOT DISTINCT FROM 'cross-site' AS "CrossSite",
               COALESCE(sum("Count") FILTER (WHERE "Minute" >= {0}), 0)::int AS "Last10",
               COALESCE(sum("Count") FILTER (WHERE "Minute" >= {1}), 0)::int AS "Last30",
               COALESCE(sum("Count"), 0)::int AS "Hour"
        FROM "SecuritySignals" WHERE "Minute" >= {2}
        GROUP BY "Kind", "Network", "Subject" IS NOT DISTINCT FROM 'cross-site'
        """;

    // Users who can reach endpoints: admins, and every role with remote control or remote background (the built-in rows included).
    private const string PrivilegedUsersSql = """
        SELECT DISTINCT ur."UserId" AS "Value" FROM "AspNetUserRoles" ur JOIN "AspNetRoles" r ON r."Id" = ur."RoleId"
        WHERE r."NormalizedName" = 'ADMIN'
           OR EXISTS (SELECT 1 FROM "RolePermissions" p WHERE p."RoleId" = r."Id" AND p."Permission" IN ('remote.control', 'remote.background'))
        """;

    private const string AdminsSql = """
        SELECT ur."UserId" AS "Value" FROM "AspNetUserRoles" ur JOIN "AspNetRoles" r ON r."Id" = ur."RoleId" WHERE r."NormalizedName" = 'ADMIN'
        """;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly SettingsStore _settings;
    private SecurityPosture? _posture;
    private DateTimeOffset _nextPosture = DateTimeOffset.MinValue;
    private Trusted? _trusted;
    private DateTimeOffset _nextTrusted = DateTimeOffset.MinValue;

    public SecurityMonitorService(IFleetoDbContextFactory dbFactory, SettingsStore settings, WorkerHeartbeat heartbeat, TimeProvider time,
        ILogger<SecurityMonitorService> logger)
        : base("security-monitor", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _settings = settings;
    }

    protected override TimeSpan Interval => SecurityRules.Interval;

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await EvaluateAsync(cancellationToken);
        return false;
    }

    /// <summary>One pass: reads the evidence, applies the findings and the blocks. Returns the findings.</summary>
    public async Task<IReadOnlyList<SecurityFinding>> EvaluateAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        await using var db = _dbFactory.CreateSystem();
        if (_posture is null || Time.GetUtcNow() >= _nextPosture)
        {
            _posture = await ReadPostureAsync(db, now, cancellationToken);
            _nextPosture = Time.GetUtcNow() + PostureInterval;
        }

        if (_trusted is null || Time.GetUtcNow() >= _nextTrusted)
        {
            _trusted = await ReadTrustedAsync(db, now, cancellationToken);
            _nextTrusted = Time.GetUtcNow() + TrustedInterval;
        }

        var evidence = await ReadEvidenceAsync(db, now, cancellationToken);
        var findings = SecurityRules.Evaluate(evidence);
        var settings = await _settings.GetAsync<SecurityMonitorSettings>(SettingKeys.SecurityMonitor, cancellationToken) ?? new SecurityMonitorSettings();
        await ApplyAsync(db, findings, settings, _trusted, now, cancellationToken);
        return findings;
    }

    /// <summary>Forgets the cached posture and trusted networks, so the next pass reads them again (tests).</summary>
    public void Refresh()
    {
        _posture = null;
        _trusted = null;
    }

    private async Task<SecurityEvidence> ReadEvidenceAsync(FleetoDbContext db, DateTime now, CancellationToken cancellationToken)
    {
        var hourAgo = now.AddHours(-1);
        var signals = (await db.Database.SqlQueryRaw<SignalRow>(SignalsSql, now.AddMinutes(-10), now.AddMinutes(-30), hourAgo)
                .ToListAsync(cancellationToken))
            .Where(r => Enum.TryParse<SecuritySignalKind>(r.Kind, out _))
            .Select(r => new SignalCount(Enum.Parse<SecuritySignalKind>(r.Kind), r.Network, r.Last10, r.Last30, r.Hour, r.CrossSite))
            .ToList();

        var failed = (await db.AuditEntries.AsNoTracking()
                .Where(a => a.Action == AuditActions.LoginFailed && a.Time >= hourAgo && a.Time <= now && a.IpAddress != null)
                .OrderByDescending(a => a.Time).Take(20_000)
                .Select(a => new { a.Time, a.ActorId, a.ActorName, a.IpAddress })
                .ToListAsync(cancellationToken))
            .Select(a => Network(a.IpAddress) is { } network
                ? new FailedSignIn(a.Time, network, a.ActorId == "unknown" ? a.ActorName : a.ActorId, a.ActorId == "unknown" ? null : a.ActorName)
                : null)
            .OfType<FailedSignIn>()
            .ToList();

        // An entry with a time in the future would be read on every pass until then; it counts once its time has come.
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(a => EventActions.Contains(a.Action) && a.Time >= hourAgo && a.Time <= now)
            .OrderBy(a => a.Id).Take(5_000)
            .ToListAsync(cancellationToken);
        var admins = entries.Any(e => e.Action == AuditActions.LockedOut)
            ? (await db.Database.SqlQueryRaw<Guid>(AdminsSql).ToListAsync(cancellationToken)).Select(g => g.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        var events = entries.Select(e => new SecurityAuditEvent(e.Id, e.Time, e.Action, e.ActorId, e.ActorName, Network(e.IpAddress), e.TargetId,
                e.Action == AuditActions.JobBatchStarted ? EndpointsOf(e.DetailsJson) : null, admins.Contains(e.TargetId)))
            .ToList();

        var newNetworks = await ReadNewNetworksAsync(db, hourAgo, cancellationToken);
        return new SecurityEvidence(now, signals, failed, events, newNetworks, _posture);
    }

    /// <summary>
    /// Networks a privileged user signed in from for the first time within the hour, while the user had signed in from another
    /// network before: the first sign-in of a new user is not news.
    /// </summary>
    private static async Task<IReadOnlyList<FirstSignInFromNetwork>> ReadNewNetworksAsync(FleetoDbContext db, DateTime since, CancellationToken cancellationToken)
    {
        var recent = await db.UserSignInNetworks.AsNoTracking().Where(n => n.FirstSeen >= since).ToListAsync(cancellationToken);
        if (recent.Count == 0)
        {
            return [];
        }

        var privileged = (await db.Database.SqlQueryRaw<Guid>(PrivilegedUsersSql).ToListAsync(cancellationToken)).ToHashSet();
        var userIds = recent.Select(n => n.UserId).Where(privileged.Contains).Distinct().ToList();
        if (userIds.Count == 0)
        {
            return [];
        }

        var earliest = await db.UserSignInNetworks.AsNoTracking().Where(n => userIds.Contains(n.UserId))
            .GroupBy(n => n.UserId).Select(g => new { UserId = g.Key, First = g.Min(n => n.FirstSeen) })
            .ToDictionaryAsync(g => g.UserId, g => g.First, cancellationToken);
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => string.IsNullOrEmpty(u.DisplayName) ? u.Email ?? string.Empty : u.DisplayName, cancellationToken);
        return recent.Where(n => userIds.Contains(n.UserId) && earliest[n.UserId] < n.FirstSeen && names.ContainsKey(n.UserId))
            .Select(n => new FirstSignInFromNetwork(n.UserId, names[n.UserId], n.Network, n.FirstSeen))
            .ToList();
    }

    private static async Task<SecurityPosture> ReadPostureAsync(FleetoDbContext db, DateTime now, CancellationToken cancellationToken)
    {
        var unusedSince = now.AddDays(-90);
        var keys = db.ApiKeys.AsNoTracking().Where(k => k.RevokedAt == null && (k.ExpiresAt == null || k.ExpiresAt > now));
        var withoutExpiry = await keys.CountAsync(k => k.ExpiresAt == null, cancellationToken);
        var unusedKeys = await keys.CountAsync(k => (k.LastUsedAt ?? k.CreatedAt) < unusedSince, cancellationToken);
        var admins = await db.Database.SqlQueryRaw<Guid>(AdminsSql).ToListAsync(cancellationToken);
        var unusedAdmins = await db.Users.AsNoTracking()
            .CountAsync(u => admins.Contains(u.Id) && (u.LastLoginAt ?? u.CreatedAt) < unusedSince, cancellationToken);
        return new SecurityPosture(withoutExpiry, unusedKeys, unusedAdmins);
    }

    private static async Task<Trusted> ReadTrustedAsync(FleetoDbContext db, DateTime now, CancellationToken cancellationToken)
    {
        var since = now - SecurityRules.TrustedNetworkAge;
        var signIns = await db.UserSignInNetworks.AsNoTracking().Where(n => n.LastSeen >= since).Select(n => n.Network).Distinct()
            .ToListAsync(cancellationToken);
        // Managed only: anybody with an enrollment token can make an agent-only endpoint appear at an address.
        // The time is written when a session opens, so an endpoint that is online counts as seen now, however long its session lasts.
        var agents = await db.Endpoints.AsNoTracking()
            .Where(e => e.Tier == EndpointTier.Managed && e.PublicIpAddress != null && (e.IsOnline || e.PublicIpSeenAt >= since))
            .Select(e => e.PublicIpAddress!).Distinct().ToListAsync(cancellationToken);
        var allows = await db.IpAllows.AsNoTracking().Select(a => a.Network).ToListAsync(cancellationToken);
        return new Trusted(
            signIns.ToHashSet(StringComparer.Ordinal),
            agents.Select(OfficeNetwork).OfType<string>().ToHashSet(StringComparer.Ordinal),
            allows.Select(a => IpNetworks.TryParse(a, out var n) ? n : (IPNetwork?)null).OfType<IPNetwork>().ToList());
    }

    /// <summary>Why a network may not be blocked automatically, or null when it may.</summary>
    internal static string? WhyNotBlocked(string network, Trusted trusted)
    {
        if (!IpNetworks.TryParse(network, out var parsed))
        {
            return "the address could not be read";
        }

        if (IpNetworks.TouchesReserved(parsed))
        {
            return "it is a private or reserved address";
        }

        if (trusted.Allows.Any(a => IpNetworks.Overlaps(a, parsed)))
        {
            return "it is an allowed address";
        }

        // A network wider than an attacker's own (a /48) may hold any number of networks to keep free.
        var wide = parsed.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6 && parsed.PrefixLength < 64;
        var office = IpNetworks.Format(IpNetworks.SignInNetwork(parsed.BaseAddress));
        if (wide ? Holds(parsed, trusted.SignInNetworks) : trusted.SignInNetworks.Contains(office))
        {
            return "a user signed in from its network in the last 30 days";
        }

        return (wide ? Holds(parsed, trusted.AgentNetworks) : trusted.AgentNetworks.Contains(office))
            ? "a managed endpoint connected from its network in the last 30 days"
            : null;
    }

    private static bool Holds(IPNetwork wide, IEnumerable<string> networks) =>
        networks.Any(n => IpNetworks.TryParse(n, out var parsed) && IpNetworks.Overlaps(wide, parsed));

    private async Task ApplyAsync(FleetoDbContext db, IReadOnlyList<SecurityFinding> findings, SecurityMonitorSettings settings, Trusted trusted,
        DateTime now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var open = await db.SecurityIncidents.Where(i => i.ResolvedAt == null).ToDictionaryAsync(i => i.Key, StringComparer.Ordinal, cancellationToken);
        var openPerKind = open.Values.Where(i => i.Network is not null).GroupBy(i => i.Kind).ToDictionary(g => g.Key, g => g.Count());
        var hourAgo = now.AddHours(-1);
        var notifiedPerKind = await db.SecurityIncidents.AsNoTracking().Where(i => i.NotifiedAt > hourAgo && i.Network != null)
            .GroupBy(i => i.Kind).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        var unannounced = new Dictionary<SecurityIncidentKind, (AlertSeverity Severity, int Unlisted)>();
        var transitions = new List<(SecurityIncident Incident, NotificationEvent Event)>();
        var blocks = await ReadBlocksAsync(db, findings, trusted, now, cancellationToken);

        foreach (var finding in findings)
        {
            var (note, until, handled) = finding is { Block: true, Network: { } network }
                ? await BlockAsync(db, finding, network, settings, blocks, now, cancellationToken)
                // Broken off TLS connections alone never block, and reach the agent port of every server on the internet.
                : (null, (DateTime?)null, finding.Kind == SecurityIncidentKind.AgentPortAttack);
            var detail = note is null ? finding.Detail : $"{finding.Detail} {note}";
            var limited = finding.Network is not null && PerAddress.Contains(finding.Kind);

            if (!open.TryGetValue(finding.Key, out var incident))
            {
                if (limited && openPerKind.GetValueOrDefault(finding.Kind) >= SecurityRules.MaxOpenPerKind)
                {
                    unannounced[finding.Kind] = (finding.Severity, unannounced.GetValueOrDefault(finding.Kind).Unlisted + 1);
                    continue;
                }

                incident = new SecurityIncident
                {
                    Id = Guid.NewGuid(),
                    Key = Truncate(finding.Key, 200),
                    Kind = finding.Kind,
                    Severity = finding.Severity,
                    Title = Truncate(finding.Title, 500),
                    Detail = Truncate(detail, 2000),
                    Network = finding.Network,
                    Count = finding.Count,
                    OpenedAt = now,
                    LastSeenAt = now,
                    BlockedUntil = until
                };
                db.SecurityIncidents.Add(incident);
                open.Add(incident.Key, incident);
                transitions.Add((incident, NotificationEvent.Opened));
                if (finding.Network is not null)
                {
                    openPerKind[finding.Kind] = openPerKind.GetValueOrDefault(finding.Kind) + 1;
                }

                if (handled)
                {
                    continue;
                }

                if (limited && notifiedPerKind.GetValueOrDefault(finding.Kind) >= SecurityRules.NotificationsPerKind)
                {
                    unannounced[finding.Kind] = (finding.Severity, unannounced.GetValueOrDefault(finding.Kind).Unlisted);
                    continue;
                }

                incident.NotifiedAt = now;
                notifiedPerKind[finding.Kind] = notifiedPerKind.GetValueOrDefault(finding.Kind) + 1;
                continue;
            }

            if (finding.Severity > incident.Severity)
            {
                transitions.Add((incident, NotificationEvent.Escalated));
                incident.Severity = finding.Severity;
            }

            incident.Title = Truncate(finding.Title, 500);
            incident.Detail = Truncate(detail, 2000);
            incident.Count = Math.Max(incident.Count, finding.Count);
            incident.LastSeenAt = now;
            incident.BlockedUntil = until ?? incident.BlockedUntil;
        }

        foreach (var (kind, (severity, unlisted)) in unannounced)
        {
            CountMany(db, open, transitions, kind, severity, openPerKind.GetValueOrDefault(kind) + unlisted, now);
        }

        var found = findings.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var incident in open.Values.Where(i => !found.Contains(i.Key) && now - i.LastSeenAt >= SecurityRules.QuietPeriodOf(i.Kind)))
        {
            incident.ResolvedAt = now;
            transitions.Add((incident, NotificationEvent.Resolved));
        }

        await db.SaveChangesAsync(cancellationToken);
        var notify = transitions.Where(t => t.Incident.NotifiedAt is not null).ToList();
        if (notify.Count > 0)
        {
            await AddNotificationsAsync(db, notify, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        foreach (var group in transitions.GroupBy(t => (t.Event, t.Incident.Kind, t.Incident.Severity)))
        {
            Logger.LogWarning("Security incident {Event}: {Kind} ({Severity}), {Count} in this pass", group.Key.Event, group.Key.Kind, group.Key.Severity,
                group.Count());
        }
    }

    /// <summary>
    /// The one incident that stands for the many of a kind that are not announced, or not even listed, one by one: a caller with an IPv6
    /// prefix, or a page that many people visit, must not fill every inbox and hold up the alerts behind it.
    /// </summary>
    private static void CountMany(FleetoDbContext db, Dictionary<string, SecurityIncident> open,
        List<(SecurityIncident Incident, NotificationEvent Event)> transitions, SecurityIncidentKind kind, AlertSeverity severity, int addresses, DateTime now)
    {
        var key = $"many:{kind}";
        if (!open.TryGetValue(key, out var incident))
        {
            incident = new SecurityIncident { Id = Guid.NewGuid(), Key = key, Kind = kind, Severity = severity, OpenedAt = now, NotifiedAt = now };
            db.SecurityIncidents.Add(incident);
            open.Add(key, incident);
            transitions.Add((incident, NotificationEvent.Opened));
        }

        incident.Count = Math.Max(incident.Count, addresses);
        incident.LastSeenAt = now;
        incident.Title = $"Many addresses at once: {Describe(kind)}";
        incident.Detail = $"Up to {incident.Count} addresses at the same time. Fleeto announces {SecurityRules.NotificationsPerKind} incidents of one kind an " +
                          $"hour one by one and lists {SecurityRules.MaxOpenPerKind}; this incident stands for the others. Fleeto still blocks every " +
                          "address it may block. Check Settings, Security for what they have in common, and block their network there if needed.";
    }

    private static string Describe(SecurityIncidentKind kind) => kind switch
    {
        SecurityIncidentKind.Scanner => "vulnerability scanners",
        SecurityIncidentKind.Enumeration => "requests for pages that do not exist",
        SecurityIncidentKind.RateLimitFlood => "requests over the rate limit",
        SecurityIncidentKind.AgentPortAttack => "refused connections to the agent gateway",
        SecurityIncidentKind.BruteForce => "failed sign-ins",
        SecurityIncidentKind.PasswordSpraying => "sign-ins to many accounts",
        _ => "calls with an invalid API key"
    };

    /// <summary>The blocks a pass needs, read once: those of the networks it found and every automatic one that is active.</summary>
    private static async Task<Blocks> ReadBlocksAsync(FleetoDbContext db, IReadOnlyList<SecurityFinding> findings, Trusted trusted, DateTime now,
        CancellationToken cancellationToken)
    {
        var blocks = new Blocks(trusted);
        var networks = findings.Where(f => f is { Block: true, Network: not null }).Select(f => f.Network!).ToHashSet(StringComparer.Ordinal);
        if (networks.Count == 0)
        {
            return blocks;
        }

        networks.UnionWith(networks.Select(PrefixOf).OfType<string>().ToList());
        var wanted = networks.ToList();
        foreach (var block in await db.IpBlocks
                     .Where(b => wanted.Contains(b.Network) || (b.Source == IpBlockSource.Automatic && b.ExpiresAt > now)).ToListAsync(cancellationToken))
        {
            blocks.ByNetwork[block.Network] = block;
            if (block.Source == IpBlockSource.Automatic && block.ExpiresAt > now)
            {
                blocks.Count(block);
            }
        }

        return blocks;
    }

    private static bool IsWhole48(string network) =>
        IpNetworks.TryParse(network, out var parsed) && parsed.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6 && parsed.PrefixLength == 48;

    /// <summary>The /48 of an IPv6 /64, or null for anything else.</summary>
    private static string? PrefixOf(string network) =>
        IpNetworks.TryParse(network, out var parsed) && parsed.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6 && parsed.PrefixLength == 64
            ? IpNetworks.Format(IpNetworks.NetworkOf(parsed.BaseAddress, 48))
            : null;

    /// <summary>
    /// Blocks the network of a finding when it may be, or explains why not. Once enough /64 networks of one IPv6 /48 are blocked, one
    /// block of the whole /48 takes their place, unless it holds a network that is kept free. Returns the sentence for the incident, the
    /// end of the block, and whether the attack is handled (blocked by Fleeto, so a background attack needs no notification).
    /// </summary>
    private async Task<(string? Note, DateTime? Until, bool Handled)> BlockAsync(FleetoDbContext db, SecurityFinding finding, string network,
        SecurityMonitorSettings settings, Blocks blocks, DateTime now, CancellationToken cancellationToken)
    {
        var background = Background.Contains(finding.Kind);
        // Web and the gateway count a caller that sends from very many /64 networks for its whole /48.
        var whole48 = IsWhole48(network);
        var prefix = whole48 ? network : PrefixOf(network);
        if (blocks.Active(network, now) is { } existing)
        {
            return (whole48 ? UntilWhole(network, existing.ExpiresAt) : Until(existing.ExpiresAt), existing.ExpiresAt, background);
        }

        if (prefix is not null && blocks.Active(prefix, now) is { } whole)
        {
            return (UntilWhole(prefix, whole.ExpiresAt), whole.ExpiresAt, background);
        }

        if (WhyNotBlocked(network, blocks.Trusted) is { } reason)
        {
            return ($"Not blocked: {reason}.", null, false);
        }

        if (!settings.AutomaticBlocking)
        {
            return ("Not blocked: automatic blocking is off in Settings, Security. Block the address there if needed.", null, false);
        }

        var inside = prefix is null ? [] : blocks.Inside(prefix);
        if (prefix is not null && (whole48 || inside.Count + 1 >= SecurityRules.BlocksPerPrefix))
        {
            // What to keep free is read again first: a block this wide must not rest on a reading of ten minutes ago.
            if (!blocks.TrustedIsFresh)
            {
                blocks.Trusted = _trusted = await ReadTrustedAsync(db, now, cancellationToken);
                _nextTrusted = Time.GetUtcNow() + TrustedInterval;
                blocks.TrustedIsFresh = true;
                if (WhyNotBlocked(network, blocks.Trusted) is { } newReason)
                {
                    return ($"Not blocked: {newReason}.", null, false);
                }
            }

            if (WhyNotBlocked(prefix, blocks.Trusted) is null && (inside.Count > 0 || blocks.ActiveAutomatic < SecurityRules.MaxAutomaticBlocks))
            {
                var latest = inside.Count == 0 ? null : inside.Max(b => b.ExpiresAt);
                db.IpBlocks.RemoveRange(inside);
                blocks.Forget(prefix);
                var block = Write(db, blocks, prefix, whole48 ? "Attacks from many networks inside it" : $"Attacks from {inside.Count + 1} networks inside it", finding, now, latest, inside.Count);
                return (UntilWhole(prefix, block.ExpiresAt), block.ExpiresAt, background);
            }

            if (inside.Count >= SecurityRules.MaxBlocksPerPrefix)
            {
                return ($"Not blocked: {inside.Count} networks of {prefix} are blocked already, and it holds a network that is never blocked " +
                        "automatically. Block the others by hand in Settings, Security if needed.", null, false);
            }
        }

        if (blocks.ActiveAutomatic >= SecurityRules.MaxAutomaticBlocks)
        {
            return ($"Not blocked: {SecurityRules.MaxAutomaticBlocks} addresses are blocked automatically already.", null, false);
        }

        var added = Write(db, blocks, network, finding.Title, finding, now, null, 0);
        return (Until(added.ExpiresAt), added.ExpiresAt, background);
    }

    /// <summary>Writes one automatic block with its audit entry; a repeat within 30 days lasts longer.</summary>
    private static IpBlock Write(FleetoDbContext db, Blocks blocks, string network, string reason, SecurityFinding finding, DateTime now,
        DateTime? notBefore, int replaced)
    {
        var block = blocks.ByNetwork.GetValueOrDefault(network);
        var times = block is { Source: IpBlockSource.Automatic } && now - block.CreatedAt <= SecurityRules.RepeatWindow ? block.Times + 1 : 1;
        var duration = SecurityRules.BlockDuration(times);
        if (finding.MinimumBlock is { } minimum && minimum > duration)
        {
            duration = minimum;
        }

        var until = now + duration;
        if (notBefore > until)
        {
            until = notBefore.Value;
        }

        if (block is null)
        {
            block = new IpBlock { Id = Guid.NewGuid(), Network = network };
            db.IpBlocks.Add(block);
            blocks.ByNetwork[network] = block;
        }

        block.Source = IpBlockSource.Automatic;
        block.Reason = Truncate(reason, 500);
        block.CreatedAt = now;
        block.ExpiresAt = until;
        block.CreatedById = null;
        block.CreatedByName = "Security monitor";
        block.Times = times;
        blocks.Count(block);
        db.AuditEntries.Add(AuditLog.ToEntry(new AuditRecord(AuditActions.IpBlockCreated, "IpBlock", block.Id.ToString(), null,
            AuditActorType.System, "security-monitor", "Security monitor",
            new { Network = network, block.Reason, ExpiresAt = until, Times = times, Kind = finding.Kind.ToString(), Replaced = replaced }), now));
        return block;
    }

    private static string UntilWhole(string prefix, DateTime? until) =>
        until is { } at
            ? $"Fleeto blocked its whole network {prefix} until {at:yyyy-MM-dd HH:mm} UTC, after attacks from many addresses in it."
            : $"Its whole network {prefix} is blocked until an admin lifts the block.";
    private static string Until(DateTime? until) =>
        until is { } at ? $"Fleeto blocked the address until {at:yyyy-MM-dd HH:mm} UTC." : "The address is blocked until an admin lifts the block.";

    /// <summary>
    /// Queues an email per recipient and a webhook per channel that receives security incidents: switched on for it by an admin,
    /// enabled, at least its minimum severity, and for a resolve only when it wants resolves. Never combined into a digest.
    /// </summary>
    internal static async Task<int> AddNotificationsAsync(FleetoDbContext db, IReadOnlyList<(SecurityIncident Incident, NotificationEvent Event)> transitions,
        DateTime now, CancellationToken cancellationToken)
    {
        var channels = await db.NotificationChannels.AsNoTracking().Where(c => c.Enabled && c.SecurityIncidents).ToListAsync(cancellationToken);
        if (channels.Count == 0)
        {
            return 0;
        }

        var instance = await InstanceQueries.GetInstanceAsync(db, cancellationToken);
        var added = 0;
        foreach (var (incident, notificationEvent) in transitions)
        {
            var receiving = channels.Where(c => c.MinimumSeverity <= incident.Severity &&
                                                (notificationEvent != NotificationEvent.Resolved || c.NotifyOnResolve)).ToList();
            var category = notificationEvent switch
            {
                NotificationEvent.Escalated => CategoryEscalated,
                NotificationEvent.Resolved => CategoryResolved,
                _ => CategoryOpened
            };

            foreach (var channel in receiving.Where(c => c is { Type: NotificationChannelType.Webhook, WebhookFormat: not null }))
            {
                var id = Guid.NewGuid();
                db.OutboxWebhooks.Add(new OutboxWebhook
                {
                    Id = id,
                    NotificationChannelId = channel.Id,
                    Category = category,
                    Payload = WebhookPayloads.SecurityIncident(channel.WebhookFormat!.Value, id, instance.Fqdn, notificationEvent, incident.Id,
                        incident.Kind.ToString(), incident.Severity, incident.Title, incident.Detail, incident.Network, incident.OpenedAt, incident.ResolvedAt,
                        instance.SecurityUrl, now),
                    NextAttemptAt = now,
                    CreatedAt = now
                });
                added++;
            }

            var recipients = receiving.Where(c => c.Type == NotificationChannelType.Email)
                .SelectMany(c => EmailAddresses.Split(c.Recipients))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (recipients.Count == 0)
            {
                continue;
            }

            var content = EmailTemplates.SecurityIncident(instance.Fqdn, notificationEvent, incident.Severity.ToString(), incident.Title, incident.Detail,
                instance.SecurityUrl);
            foreach (var recipient in recipients)
            {
                db.OutboxEmails.Add(OutboxEmails.Create(recipient, content, category, now));
                added++;
            }
        }

        return added;
    }

    private static string? Network(string? address) =>
        IPAddress.TryParse(address, out var parsed) ? IpNetworks.Format(IpNetworks.AttackerNetwork(parsed)) : null;

    /// <summary>The network kept free for an address: an IPv4 /24, because an office can leave through any address of it, or an IPv6 /64.</summary>
    private static string? OfficeNetwork(string? address) =>
        IPAddress.TryParse(address, out var parsed) ? IpNetworks.Format(IpNetworks.SignInNetwork(parsed)) : null;

    /// <summary>The number of endpoints of a batch of jobs, or null when the details hold none: one odd entry never stops a pass.</summary>
    private static int? EndpointsOf(string detailsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(detailsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("Endpoints", out var value) &&
                   value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) ? count : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string value, int max) => SafeText.Cut(value, max);

    /// <summary>What is never blocked automatically: networks users signed in from, networks of managed endpoints, allowed addresses.</summary>
    internal sealed record Trusted(HashSet<string> SignInNetworks, HashSet<string> AgentNetworks, IReadOnlyList<IPNetwork> Allows);

    /// <summary>The blocks of one pass in memory, kept in step with what the pass adds and removes.</summary>
    private sealed class Blocks(Trusted trusted)
    {
        private readonly Dictionary<string, List<IpBlock>> _inside = new(StringComparer.Ordinal);

        public Trusted Trusted { get; set; } = trusted;

        public bool TrustedIsFresh { get; set; }

        public Dictionary<string, IpBlock> ByNetwork { get; } = new(StringComparer.Ordinal);

        public int ActiveAutomatic { get; private set; }

        /// <summary>The block of exactly this network, manual or automatic, when it has not ended.</summary>
        public IpBlock? Active(string network, DateTime now) =>
            ByNetwork.TryGetValue(network, out var block) && (block.ExpiresAt is null || block.ExpiresAt > now) ? block : null;

        /// <summary>The active automatic blocks of /64 networks inside a /48.</summary>
        public IReadOnlyList<IpBlock> Inside(string prefix) => _inside.TryGetValue(prefix, out var blocks) ? blocks : [];

        public void Count(IpBlock block)
        {
            ActiveAutomatic++;
            if (PrefixOf(block.Network) is { } prefix)
            {
                if (!_inside.TryGetValue(prefix, out var blocks))
                {
                    _inside[prefix] = blocks = [];
                }

                blocks.Add(block);
            }
        }

        public void Forget(string prefix)
        {
            if (_inside.Remove(prefix, out var blocks))
            {
                ActiveAutomatic -= blocks.Count;
                blocks.ForEach(b => ByNetwork.Remove(b.Network));
            }
        }
    }

    private sealed class SignalRow
    {
        public string Kind { get; set; } = string.Empty;
        public string Network { get; set; } = string.Empty;
        public bool CrossSite { get; set; }
        public int Last10 { get; set; }
        public int Last30 { get; set; }
        public int Hour { get; set; }
    }
}
