using System.Security.Cryptography;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Settings;
using Fleeto.Infrastructure.StatusPages;
using Fleeto.StatusPages;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.StatusPages;

/// <summary>
/// Announces an update of Fleeto on the status pages (0.9.0). <c>install.sh</c> runs it in a container of its own:
/// <c>fleeto-workers announce-update check|start|end</c>. It never fails an update: every result is an exit code.
/// </summary>
public sealed class UpdateAnnouncer
{
    public const int Done = 0;
    public const int Failed = 1;

    /// <summary>No status host or no published page, so there is nothing to ask.</summary>
    public const int NothingToAnnounce = 3;

    /// <summary>For taking back an announcement that did not succeed; install.sh waits a minute for the command, which itself takes at most 45 seconds.</summary>
    private static readonly TimeSpan ClearLimit = TimeSpan.FromSeconds(10);

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly SettingsStore _settings;
    private readonly StatusKeyStore _keys;
    private readonly StatusHostClient _client;
    private readonly TimeProvider _time;

    public UpdateAnnouncer(IFleetoDbContextFactory dbFactory, SettingsStore settings, StatusKeyStore keys, StatusHostClient client, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _keys = keys;
        _client = client;
        _time = time;
    }

    public async Task<(int ExitCode, string Text)> RunAsync(string step, CancellationToken cancellationToken)
    {
        if (step is not ("check" or "start" or "end"))
        {
            return (Failed, "Use announce-update check, start or end.");
        }

        var host = await _settings.GetAsync<StatusHostSettings>(SettingKeys.StatusHost, cancellationToken);
        await using var db = _dbFactory.CreateSystem();
        if (host is not { IsComplete: true } || !await db.StatusPages.AnyAsync(p => p.PublishedAt != null && p.DeletedAt == null, cancellationToken))
        {
            return (NothingToAnnounce, "No status page is published.");
        }

        if (step == "check")
        {
            // install.sh shows the second line at the end of an update.
            return (Done, "Status pages are published." +
                (await _settings.GetAsync<StatusHostState>(SettingKeys.StatusHostState, cancellationToken) is { } state && StatusHostHealth.IsOutdated(state)
                    ? $"\nThe status host runs {state.Version}; {StatusProtocol.HostVersion} is available. {StatusHostHealth.HowToUpdate}" : string.Empty));
        }

        var now = _time.GetUtcNow().UtcDateTime;
        byte[]? key = null;
        var announced = false;
        try
        {
            // Before the message: a snapshot that is sent after it would end the announcement.
            await _settings.SetStringAsync(SettingKeys.StatusUpdateAnnouncedAt, step == "start" ? now.ToString("O") : string.Empty, false, null, cancellationToken);
            var instanceId = await db.InstanceSettings.AsNoTracking().Select(i => i.InstanceId).SingleAsync(cancellationToken);
            key = await _keys.OpenAsync(cancellationToken);
            await _client.SendAsync(host.Fqdn, new StatusMessage
            {
                Format = StatusProtocol.Format,
                InstanceId = instanceId,
                SentAt = _time.GetUtcNow().UtcDateTime,
                Kind = step == "start" ? StatusMessageKind.UpdateStarted : StatusMessageKind.UpdateEnded
            }, key, cancellationToken);
            announced = true;
            return (Done, step == "start" ? "The update is announced on the status pages." : "The end of the update is announced on the status pages.");
        }
        catch (StatusHostException ex)
        {
            return (Failed, ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (Failed, "The status host did not answer in time.");
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            if (step == "start" && !announced)
            {
                // Not announced, so the pages keep getting snapshots as long as the workers run. However the start ended, also when its time
                // was up, so with a limit of its own.
                using var limit = new CancellationTokenSource(ClearLimit);
                await _settings.SetStringAsync(SettingKeys.StatusUpdateAnnouncedAt, string.Empty, false, null, limit.Token);
            }
        }
    }
}
