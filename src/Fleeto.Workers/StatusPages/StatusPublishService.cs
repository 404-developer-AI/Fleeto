using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Settings;
using Fleeto.Infrastructure.StatusPages;
using Fleeto.StatusPages;
using Fleeto.Workers.Common;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.StatusPages;

/// <summary>
/// Sends a signed snapshot of every published page to the status host once a minute (0.9.0, STATUS-PAGES.md) and stores the measurements in its
/// answer. The content of a page goes along only when it changed or the status host misses it. Without a valid license no snapshot is sent, and
/// the pages say by themselves that the monitoring is interrupted; only a page that a user withdraws is still taken away.
/// </summary>
public sealed class StatusPublishService : WorkerLoop
{
    /// <summary>Room for content in one message; what does not fit goes with the next one, the page that waited longest first.</summary>
    internal const int ContentBudget = StatusProtocol.MaxMessageBytes * 5 / 8;

    /// <summary>A status host that was left removes the pages by itself after this long without a snapshot.</summary>
    private static readonly TimeSpan LeavingFor = TimeSpan.FromDays(30);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly LicenseService _licenses;
    private readonly SettingsStore _settings;
    private readonly StatusKeyStore _keys;
    private readonly StatusHostClient _client;
    private readonly CircuitBreaker _breaker;
    private readonly Dictionary<Guid, (string Hash, DateTime At)> _delivered = [];
    private readonly Lock _sending = new();
    private DateTime _lastSent;

    public StatusPublishService(IFleetoDbContextFactory dbFactory, LicenseService licenses, SettingsStore settings, StatusKeyStore keys, StatusHostClient client,
        WorkerHeartbeat heartbeat, TimeProvider time, ILogger<StatusPublishService> logger)
        : base("status-publish", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _licenses = licenses;
        _settings = settings;
        _keys = keys;
        _client = client;
        _breaker = new CircuitBreaker(5, TimeSpan.FromMinutes(3), time);
    }

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await PublishAsync(cancellationToken);
        return false;
    }

    /// <summary>Sends one snapshot, or without a license what was withdrawn. Returns whether the status host accepted it.</summary>
    public async Task<bool> PublishAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(await _settings.GetStringAsync(SettingKeys.StatusKeyRenewalAskedAt, cancellationToken)))
        {
            await _keys.RenewAsync(cancellationToken);
        }

        await LeaveAsync(cancellationToken);
        if (await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken) is not { IsComplete: true } host || _breaker.IsOpen
            || await IsUpdatingAsync(cancellationToken))
        {
            return false;
        }

        var state = await _settings.GetAsync<StatusHostState>(SettingKeys.StatusHostState, cancellationToken) is { } known && known.Fqdn == host.Fqdn
            ? known : new StatusHostState { Fqdn = host.Fqdn };
        var now = Time.GetUtcNow().UtcDateTime;
        var licensed = (await _licenses.GetStatusAsync(cancellationToken)).AllowsManaged;
        if (!licensed && state.LastSuccessAt is null)
        {
            // This status host never got a page.
            return false;
        }

        var (message, hashes) = licensed ? await SnapshotAsync(host, state, now, cancellationToken) : (await WithdrawalAsync(host, cancellationToken), []);
        if (!licensed && HashOf(message.Pages) == state.PagesHash)
        {
            return false;
        }

        var key = await _keys.OpenAsync(cancellationToken);
        StatusAnswer answer;
        try
        {
            answer = await _client.SendAsync(host.Fqdn, message, key, cancellationToken);
        }
        catch (StatusHostException ex)
        {
            if (ex.Answer == HttpStatusCode.Unauthorized && await AnnounceKeyAsync(host.Fqdn, message.InstanceId, cancellationToken) is true)
            {
                // The next snapshot is signed with the key it knows now.
                return false;
            }

            _breaker.RecordFailure();
            var problem = licensed || ex.Answer != HttpStatusCode.BadRequest ? ex.Message
                : $"A page that was taken offline, deleted or renewed is still shown at its old address: the status host cannot take it away without a valid license. {StatusHostHealth.HowToUpdate}";
            if (state.Problem != problem)
            {
                Logger.LogWarning("A message was not delivered to the status host: {Message}", problem);
            }

            await _settings.SetAsync(SettingKeys.StatusHostState, state with { FailingSince = state.FailingSince ?? now, Problem = problem }, false, null,
                cancellationToken);
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        _breaker.RecordSuccess();
        if (!licensed)
        {
            // What was delivered before is unknown to a snapshot after this, so that one sends every page again.
            _delivered.Clear();
            await _settings.SetAsync(SettingKeys.StatusHostState, state with
            {
                LastSuccessAt = now, FailingSince = null, Problem = null, Version = Printable(answer.Version), Formats = [.. answer.Formats.Take(20)],
                PagesHash = HashOf(message.Pages)
            }, false, null, cancellationToken);
            return true;
        }

        Remember(message, hashes, answer, now);
        await StoreAsync(state, answer, HashOf(message.Pages), now, cancellationToken);
        return true;
    }

    /// <summary>
    /// The status host refused the key: it may still know the one before it, which then announces the new one. Returns whether it took it,
    /// or null when it did not answer that. A status host that knows neither needs the link line, as its refusal says.
    /// </summary>
    private async Task<bool?> AnnounceKeyAsync(string fqdn, Guid instanceId, CancellationToken cancellationToken)
    {
        if (await _keys.OpenPreviousAsync(cancellationToken) is not { } previous)
        {
            return false;
        }

        try
        {
            await _client.SendAsync(fqdn, new StatusMessage
            {
                Format = StatusProtocol.Format, InstanceId = instanceId, SentAt = NextTime(), Kind = StatusMessageKind.KeyChanged,
                NextPublicKey = Convert.ToBase64String(previous.NextPublicKey)
            }, previous.PrivateKey, cancellationToken);
            Logger.LogInformation("The status host uses the new status key.");
            return true;
        }
        catch (StatusHostException ex)
        {
            return ex.Answer is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest ? false : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(previous.PrivateKey);
        }
    }

    /// <summary>
    /// Takes the pages off every status host this instance no longer uses. All at the same time, so one that does not answer holds up neither the
    /// others nor the pages; it gets another try with the next run, for as long as a status host keeps pages without a snapshot.
    /// </summary>
    private async Task LeaveAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var rows = await db.Settings.AsNoTracking()
            .Where(s => (s.Key == SettingKeys.StatusHostLeft || s.Key.StartsWith(SettingKeys.StatusHostLeftPrefix)) && s.Value != "")
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return;
        }

        var current = (await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken))?.Fqdn;
        var instanceId = await db.InstanceSettings.AsNoTracking().Select(i => i.InstanceId).SingleAsync(cancellationToken);
        var now = Time.GetUtcNow().UtcDateTime;
        var key = await _keys.OpenAsync(cancellationToken);
        try
        {
            await Task.WhenAll(rows.Select(async row =>
            {
                // 0.9.0 wrote the name alone, and the time of the row says when.
                var left = row.Key == SettingKeys.StatusHostLeft ? new LeftStatusHost { Fqdn = row.Value, LeftAt = row.UpdatedAt }
                    : await _settings.GetAsync<LeftStatusHost>(row.Key, cancellationToken);
                if (left is null || left.Fqdn == current || !await LeaveAsync(left, instanceId, key, now, cancellationToken))
                {
                    return;
                }

                // Only what was read: an admin may have come back to this one and left it again.
                await using var own = _dbFactory.CreateSystem();
                await own.Settings.Where(s => s.Key == row.Key && s.Value == row.Value)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Value, string.Empty).SetProperty(x => x.UpdatedAt, now), cancellationToken);
            }));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Returns whether Fleeto is done with this one: the pages are off, or asking again changes nothing.</summary>
    private async Task<bool> LeaveAsync(LeftStatusHost left, Guid instanceId, byte[] key, DateTime now, CancellationToken cancellationToken)
    {
        if (now - left.LeftAt > LeavingFor)
        {
            Logger.LogWarning("A status host that is no longer used did not take the pages off in {Days} days. Fleeto stops asking.", LeavingFor.Days);
            return true;
        }

        try
        {
            await _client.SendAsync(left.Fqdn, new StatusMessage
            {
                Format = StatusProtocol.Format, InstanceId = instanceId, SentAt = NextTime(), Kind = StatusMessageKind.Removed
            }, key, cancellationToken);
            Logger.LogInformation("The pages were taken off a status host that is no longer used.");
            return true;
        }
        catch (StatusHostException ex) when (ex.Answer is not (HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest))
        {
            Logger.LogWarning("The pages were not taken off a status host that is no longer used: {Message}", ex.Message);
            return false;
        }
        catch (StatusHostException ex)
        {
            if (ex.Answer == HttpStatusCode.Unauthorized && await AnnounceKeyAsync(left.Fqdn, instanceId, cancellationToken) is not false)
            {
                // The key was renewed and this one did not hear it. It knows the new one with the next run, or it did not answer.
                return false;
            }

            // It answered and will not change its mind. It removes pages that get no snapshot by itself after 30 days.
            Logger.LogWarning("A status host that is no longer used refused to take the pages off: {Message}", ex.Message);
            return true;
        }
    }

    /// <summary>Two messages never have the same time; the status host takes the second one for a replay.</summary>
    private DateTime NextTime()
    {
        lock (_sending)
        {
            var now = Time.GetUtcNow().UtcDateTime;
            return _lastSent = now > _lastSent ? now : _lastSent.AddMilliseconds(1);
        }
    }
    /// <summary>The pages and targets that stay. A page the status host does not have is ignored there, so nothing new appears without a license.</summary>
    private async Task<StatusMessage> WithdrawalAsync(StatusHostSettings host, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var pages = await db.StatusPages.AsNoTracking().Where(p => p.PublishedAt != null && p.DeletedAt == null).OrderBy(p => p.CreatedAt)
            .Take(StatusProtocol.MaxPages).ToListAsync(cancellationToken);
        var targets = await StatusTargetService.Active(db, publishedOnly: true).Take(StatusProtocol.MaxTargets).ToListAsync(cancellationToken);
        return new StatusMessage
        {
            Format = StatusProtocol.Format,
            InstanceId = await db.InstanceSettings.AsNoTracking().Select(i => i.InstanceId).SingleAsync(cancellationToken),
            SentAt = NextTime(),
            Kind = StatusMessageKind.Withdrawn,
            // The hash is part of the format; without content it says nothing.
            Pages = [.. pages.Select(p => new PageEntry { Id = p.Id, Host = host.Domain, Path = p.Path, Hash = StatusProtocol.HashOf(string.Empty) })],
            Targets = [.. targets.Select(StatusTargetService.Measuring).Where(StatusMessageRules.IsTarget)]
        };
    }

    private static string HashOf(IEnumerable<PageEntry> pages) =>
        StatusProtocol.HashOf(string.Join("\n", pages.OrderBy(p => p.Id).Select(p => $"{p.Id:N} {p.Host} {p.Path}")));

    private async Task<(StatusMessage Message, Dictionary<Guid, string> Hashes)> SnapshotAsync(StatusHostSettings host, StatusHostState state, DateTime now,
        CancellationToken cancellationToken)
    {
        var look = await _settings.GetAsync<StatusPageLook>(SettingKeys.StatusPageLook, cancellationToken) ?? new StatusPageLook();
        await using var db = _dbFactory.CreateSystem();
        var instanceId = await db.InstanceSettings.AsNoTracking().Select(i => i.InstanceId).SingleAsync(cancellationToken);
        // Status pages are part of managed: an instance without managed endpoints publishes none.
        var pages = await db.Endpoints.AnyAsync(e => e.Tier == EndpointTier.Managed, cancellationToken)
            ? await db.StatusPages.AsNoTracking().Where(p => p.PublishedAt != null && p.DeletedAt == null).OrderBy(p => p.CreatedAt)
                .Take(StatusProtocol.MaxPages).ToListAsync(cancellationToken)
            : [];
        var targets = pages.Count == 0 ? [] : await StatusTargetService.Active(db, publishedOnly: true).Take(StatusProtocol.MaxTargets).ToListAsync(cancellationToken);
        var contents = await StatusPageContents.BuildAsync(db, pages, look, now, cancellationToken);

        var entries = new Dictionary<Guid, PageEntry>();
        var hashes = new Dictionary<Guid, string>();
        var room = ContentBudget;
        foreach (var page in pages.OrderBy(p => _delivered.TryGetValue(p.Id, out var sent) ? sent.At : DateTime.MinValue))
        {
            var content = contents[page.Id];
            if (StatusMessageRules.RefuseContent(content) is { } reason)
            {
                // The status host would refuse the whole message. The other pages go on; this one keeps what is there.
                Logger.LogError("Status page {PageId} is left out of the snapshot: {Reason}", page.Id, reason);
                if (_delivered.TryGetValue(page.Id, out var before))
                {
                    entries[page.Id] = new PageEntry { Id = page.Id, Host = host.Domain, Path = page.Path, Hash = before.Hash };
                    hashes[page.Id] = before.Hash;
                }

                continue;
            }

            var (packed, hash) = StatusProtocol.Pack(content);
            var send = !(_delivered.TryGetValue(page.Id, out var known) && known.Hash == hash) && packed.Length <= room;
            room -= send ? packed.Length : 0;
            hashes[page.Id] = hash;
            entries[page.Id] = new PageEntry { Id = page.Id, Host = host.Domain, Path = page.Path, Hash = hash, Content = send ? packed : null };
        }

        return (new StatusMessage
        {
            Format = StatusProtocol.Format,
            InstanceId = instanceId,
            SentAt = NextTime(),
            Kind = StatusMessageKind.Snapshot,
            Pages = [.. entries.Values],
            Targets = [.. targets.Select(StatusTargetService.Measuring).Where(StatusMessageRules.IsTarget)],
            StoredMeasurement = state.StoredMeasurement
        }, hashes);
    }

    private void Remember(StatusMessage message, Dictionary<Guid, string> hashes, StatusAnswer answer, DateTime now)
    {
        foreach (var id in _delivered.Keys.Where(id => !hashes.ContainsKey(id)).ToList())
        {
            _delivered.Remove(id);
        }

        foreach (var page in message.Pages.Where(p => p.Content is not null))
        {
            _delivered[page.Id] = (hashes[page.Id], now);
        }

        foreach (var id in answer.MissingPages)
        {
            _delivered.Remove(id);
        }
    }

    /// <summary>The measurements and the number of the last one in one transaction, so none is lost and none counts twice.</summary>
    private async Task StoreAsync(StatusHostState state, StatusAnswer answer, string pagesHash, DateTime now, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var measurements = answer.Measurements.Where(m => m is not null).Take(StatusProtocol.MaxMeasurements).ToList();
        await StatusTargetWriter.ApplyAsync(db, StatusTargetPlace.StatusHost, measurements, now, cancellationToken);
        var next = new StatusHostState
        {
            Fqdn = state.Fqdn,
            LastSuccessAt = now,
            Version = Printable(answer.Version),
            Formats = [.. answer.Formats.Take(20)],
            PagesHash = pagesHash,
            // As the status host numbered them; it only uses the number to drop what is stored here.
            StoredMeasurement = measurements.Count == 0 ? state.StoredMeasurement : Math.Max(0, measurements.Max(m => m.Id))
        };
        await SettingsStore.WriteAsync(db, SettingKeys.StatusHostState, next, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>After an update was announced nothing is sent until its end, because a snapshot ends the announcement.</summary>
    private async Task<bool> IsUpdatingAsync(CancellationToken cancellationToken) =>
        DateTime.TryParse(await _settings.GetStringAsync(SettingKeys.StatusUpdateAnnouncedAt, cancellationToken), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var announced)
        && !StoredTimes.IsDue(announced, StatusProtocol.MaxAnnouncedUpdate, Time.GetUtcNow());

    private static string Printable(string version) => new([.. version.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-').Take(40)]);
}
