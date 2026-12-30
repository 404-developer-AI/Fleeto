using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Services;
using Fleeto.Workers.Alerts;
using Fleeto.Workers.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Tests;

/// <summary>
/// The patch scans of the Fleeto agent become patch state (0.9.0 step 1): the newest scan of an endpoint is its state and missing
/// updates, a package that fixes an open finding carries its CVEs and severity, a scan that read nothing never makes an endpoint look
/// compliant, an endpoint Action1 patches is left alone, and the "Missing updates" check, "Scan now" and the stale alert follow.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class PatchScanWriterTests
{
    private readonly WorkersFixture _fixture;

    public PatchScanWriterTests(WorkersFixture fixture) => _fixture = fixture;

    private static PatchScanUpdate Update(string name, string version, string installed = "1.0", bool security = false, string origin = "jammy-updates",
        bool removal = false, string severity = "") =>
        new($"{name}:amd64", name, version, installed, security, origin, string.Empty, severity, false, removal);

    private async Task<Endpoint> LinuxEndpointAsync(string osName = "Ubuntu 22.04.4 LTS", string action1AgentId = "")
    {
        await _fixture.Db.LoadTestLicenseAsync(1000);
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "LNX-" + Guid.NewGuid().ToString("N")[..6], EndpointClass.Server);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.OsPlatform, "linux").SetProperty(e => e.OsName, osName).SetProperty(e => e.IsOnline, true)
            .SetProperty(e => e.AgentVersion, PatchScanRules.MinimumAgentVersion));
        db.InventorySnapshots.Add(new InventorySnapshot
        {
            EndpointId = endpoint.Id, ClientId = endpoint.ClientId, ReceivedAt = _fixture.Now, Hash = "h", Action1AgentId = action1AgentId
        });
        await db.SaveChangesAsync();
        return await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id);
    }

    private async Task<PatchScan> ScanAsync(Endpoint endpoint, IReadOnlyList<PatchScanUpdate> updates, string? problem = null, Guid? requestId = null,
        string tool = "apt")
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var scan = new PatchScan
        {
            Id = Guid.CreateVersion7(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, AgentScanId = Guid.NewGuid(), ReceivedAt = _fixture.Now,
            Tool = tool, Problem = problem, RestartRequired = true, UpdateCount = updates.Count, RequestId = requestId,
            AgentVersion = PatchScanRules.MinimumAgentVersion, UpdatesJson = PatchScanRules.Serialize(updates)
        };
        db.PatchScans.Add(scan);
        await db.SaveChangesAsync();
        return scan;
    }

    private async Task<(EndpointPatchState? State, List<EndpointMissingUpdate> Missing)> StateAsync(Guid endpointId)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return (await db.EndpointPatchStates.AsNoTracking().SingleOrDefaultAsync(s => s.EndpointId == endpointId),
            await db.EndpointMissingUpdates.AsNoTracking().Where(u => u.EndpointId == endpointId).OrderBy(u => u.Name).ToListAsync());
    }

    [Fact]
    public async Task The_newest_scan_becomes_the_patch_state_and_a_row_that_stays_keeps_when_it_was_first_seen()
    {
        var endpoint = await LinuxEndpointAsync();
        await ScanAsync(endpoint, [Update("libssl3", "3.0.2-0ubuntu1.12", "3.0.2-0ubuntu1.10", security: true, origin: "jammy-security"),
            Update("tzdata", "2024a"), Update("oldpkg", "", removal: true)]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        var (state, missing) = await StateAsync(endpoint.Id);
        Assert.NotNull(state);
        Assert.Equal(PatchEngine.Fleeto, state.Engine);
        Assert.Equal("apt", state.ScanTool);
        Assert.Equal(string.Empty, state.ExternalEndpointId);
        Assert.True(state.RebootRequired);
        // The removal is listed but is not a missing update.
        Assert.Equal((0, 2), (state.MissingCritical, state.MissingOther));
        Assert.Equal(["libssl3", "oldpkg", "tzdata"], missing.Select(u => u.Name));
        Assert.Equal(PatchScanRules.SecurityType, missing[0].UpdateType);
        Assert.Equal("jammy-security", missing[0].Origin);
        Assert.True(missing[1].Removal);
        var firstSeen = missing[0].FirstSeenAt;
        var keptId = missing[0].Id;

        _fixture.Db.Time.Advance(TimeSpan.FromHours(6));
        await ScanAsync(endpoint, [Update("libssl3", "3.0.2-0ubuntu1.12", "3.0.2-0ubuntu1.10", security: true, origin: "jammy-security")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        (state, missing) = await StateAsync(endpoint.Id);
        var row = Assert.Single(missing);
        Assert.Equal((keptId, firstSeen), (row.Id, row.FirstSeenAt));
        Assert.Equal(_fixture.Now, state!.ProductLastSeenAt!.Value, TimeSpan.FromSeconds(1));
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.False(await db.PatchScans.AnyAsync(s => s.EndpointId == endpoint.Id && s.ProcessedAt == null));
    }

    [Fact]
    public async Task A_new_version_of_a_missing_package_starts_its_own_wait_and_keeps_when_the_package_was_first_seen()
    {
        var endpoint = await LinuxEndpointAsync();
        await ScanAsync(endpoint, [Update("curl", "8.5.0-2")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        var first = Assert.Single((await StateAsync(endpoint.Id)).Missing);
        Assert.Equal(first.FirstSeenAt, first.VersionSince);

        _fixture.Db.Time.Advance(TimeSpan.FromHours(6));
        await ScanAsync(endpoint, [Update("curl", "8.5.0-2")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        Assert.Equal(first.VersionSince, Assert.Single((await StateAsync(endpoint.Id)).Missing).VersionSince);

        _fixture.Db.Time.Advance(TimeSpan.FromHours(6));
        await ScanAsync(endpoint, [Update("curl", "8.5.0-3")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        var renewed = Assert.Single((await StateAsync(endpoint.Id)).Missing);
        Assert.Equal((first.Id, first.FirstSeenAt), (renewed.Id, renewed.FirstSeenAt));
        Assert.Equal(_fixture.Now, renewed.VersionSince!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_package_that_fixes_an_open_finding_carries_its_CVEs_its_severity_and_the_date_of_its_advisory()
    {
        var endpoint = await LinuxEndpointAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.EndpointVulnerabilities.AddRange(
                Finding(endpoint, "CVE-2024-0001", "openssl", ["libssl3", "openssl"], "3.0.2-0ubuntu1.12", VulnerabilitySeverity.High, "USN-6000-1"),
                Finding(endpoint, "CVE-2024-0002", "openssl", ["libssl3", "openssl"], "3.0.2-0ubuntu1.11", VulnerabilitySeverity.Critical, "USN-5990-1"),
                // Fixed only by a newer version than the update installs: not fixed by it.
                Finding(endpoint, "CVE-2024-0003", "openssl", ["libssl3"], "3.0.2-0ubuntu1.20", VulnerabilitySeverity.Critical, "USN-7000-1"));
            var feed = "patch-test-" + Guid.NewGuid().ToString("N")[..8];
            db.VulnerabilityFeeds.Add(new VulnerabilityFeed { Key = feed });
            db.VulnerabilityFeedRecords.Add(new VulnerabilityFeedRecord
            {
                Feed = feed, Distribution = "ubuntu", Release = "22.04", Package = "openssl", Cve = "CVE-2024-0002",
                Status = VulnerabilityRecordStatus.Fixed, FixedVersion = "3.0.2-0ubuntu1.11", Advisory = "USN-5990-1",
                PublishedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)
            });
            await db.SaveChangesAsync();
        }

        await ScanAsync(endpoint, [Update("libssl3", "3.0.2-0ubuntu1.12", "3.0.2-0ubuntu1.10")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        var (state, missing) = await StateAsync(endpoint.Id);
        var row = Assert.Single(missing);
        Assert.Equal(["CVE-2024-0001", "CVE-2024-0002"], row.Cves);
        Assert.Equal(PatchSeverity.Critical, row.Severity);
        Assert.Equal(PatchScanRules.SecurityType, row.UpdateType);
        Assert.Equal(new DateOnly(2026, 10, 1), row.ReleaseDate);
        Assert.Equal((1, 0), (state!.MissingCritical, state.MissingOther));
    }

    private EndpointVulnerability Finding(Endpoint endpoint, string cve, string package, string[] binaries, string fixedVersion,
        VulnerabilitySeverity severity, string advisory) => new()
    {
        ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Cve = cve, Package = package, Binaries = binaries, InstalledVersion = "3.0.2-0ubuntu1.10",
        FixedVersion = fixedVersion, State = VulnerabilityFixState.Fixable, Severity = severity, Advisory = advisory, FirstSeenAt = _fixture.Now
    };

    [Fact]
    public async Task A_scan_that_read_nothing_never_makes_the_endpoint_look_compliant_and_its_scans_turn_stale()
    {
        var endpoint = await LinuxEndpointAsync();
        await ScanAsync(endpoint, [], problem: "dpkg was interrupted. Run dpkg --configure -a on the endpoint.");
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        var (state, _) = await StateAsync(endpoint.Id);
        Assert.NotNull(state);
        Assert.Null(state.ProductLastSeenAt);
        Assert.Contains("dpkg was interrupted", state.ScanProblem);
        Assert.Equal(_fixture.Now, state.ScanFailingSince!.Value, TimeSpan.FromSeconds(1));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // One failed scan of a new endpoint is not an alert yet.
            Assert.False(await db.Alerts.AnyAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState));
        }

        // Its scans keep failing for longer than the stale period: the alert opens with the problem.
        _fixture.Db.Time.Advance(PatchScanRules.StaleAfter + TimeSpan.FromHours(1));
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState && a.State == AlertState.Open);
            Assert.Contains("dpkg was interrupted", alert.Detail);
        }

        await ScanAsync(endpoint, [Update("curl", "7.81.0-1ubuntu1.20")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        await ScanAsync(endpoint, [], problem: "Could not get the lock /var/lib/dpkg/lock-frontend.");
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        var (after, missing) = await StateAsync(endpoint.Id);
        // What an earlier scan read is no longer the state of now.
        Assert.False(PatchStateRules.IsCurrent(after!, true, _fixture.Now));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.False(await db.EndpointPatchStates.Where(PatchStateRules.Current(true, _fixture.Now)).AnyAsync(s => s.EndpointId == endpoint.Id));
        }

        // The failed scan kept what the scan before it read.
        Assert.Equal("curl", Assert.Single(missing).Name);
        Assert.Equal(1, after!.MissingOther);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var alert = await db.Alerts.AsNoTracking().SingleAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState);
            Assert.Equal((AlertState.Resolved, PatchScanWriter.FreshReason), (alert.State, alert.ResolvedReason));
        }

        _fixture.Db.Time.Advance(PatchScanRules.StaleAfter + TimeSpan.FromHours(1));
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.True(await db.Alerts.AnyAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState && a.State == AlertState.Open));
        }
    }

    [Fact]
    public async Task The_alert_about_failing_scans_reaches_the_people_who_get_alerts_and_so_does_its_end()
    {
        var mailbox = $"scan-{Guid.NewGuid():N}@test.example";
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.NotificationChannels.Add(new NotificationChannel
            {
                Id = Guid.NewGuid(), Name = "Scan " + mailbox[..14], Recipients = mailbox, MinimumSeverity = AlertSeverity.Warning, NotifyOnResolve = true,
                CreatedAt = _fixture.Now, UpdatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        try
        {
            async Task<List<string>> MailAsync(Guid endpointId)
            {
                await using var db = _fixture.Db.DbFactory.CreateSystem();
                return await db.OutboxEmails.AsNoTracking().Where(e => e.ToAddress == mailbox && e.HtmlBody.Contains(endpointId.ToString()))
                    .OrderBy(e => e.CreatedAt).Select(e => e.Category).ToListAsync();
            }

            // Once found by the sweep, once by a scan that fails again.
            var swept = await LinuxEndpointAsync();
            var scanned = await LinuxEndpointAsync();
            await ScanAsync(swept, [], problem: "dpkg was interrupted.");
            await ScanAsync(scanned, [], problem: "dpkg was interrupted.");
            await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
            _fixture.Db.Time.Advance(PatchScanRules.StaleAfter + TimeSpan.FromHours(1));
            await ScanAsync(scanned, [], problem: "dpkg was interrupted.");
            await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
            Assert.Equal([AlertNotificationService.CategoryOpened], await MailAsync(scanned.Id));
            await _fixture.PatchScans().SweepAsync(CancellationToken.None);
            Assert.Equal([AlertNotificationService.CategoryOpened], await MailAsync(swept.Id));

            _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
            await ScanAsync(swept, []);
            await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
            Assert.Equal([AlertNotificationService.CategoryOpened, AlertNotificationService.CategoryResolved], await MailAsync(swept.Id));
        }
        finally
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.NotificationChannels.Where(c => c.Recipients == mailbox).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task An_endpoint_Action1_patches_gets_no_Fleeto_state_and_one_that_got_an_Action1_agent_loses_it()
    {
        var action1 = await LinuxEndpointAsync(action1AgentId: "a1-agent");
        await ScanAsync(action1, [Update("curl", "7.81.0-1ubuntu1.20")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        Assert.Null((await StateAsync(action1.Id)).State);

        var endpoint = await LinuxEndpointAsync();
        await ScanAsync(endpoint, [Update("curl", "7.81.0-1ubuntu1.20")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        Assert.NotNull((await StateAsync(endpoint.Id)).State);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.InventorySnapshots.Where(i => i.EndpointId == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Action1AgentId, "a1-new"));
        }

        Assert.Equal(1, await _fixture.PatchScans().SweepAsync(CancellationToken.None));
        var (state, missing) = await StateAsync(endpoint.Id);
        Assert.Null(state);
        Assert.Empty(missing);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // The configuration is signed again without the scan interval.
            Assert.True(await db.ConfigChangeEvents.AnyAsync(c => c.Scope == ConfigChangeScope.Endpoint && c.ScopeId == endpoint.Id));
        }
    }

    [Theory]
    [InlineData("windows", "Windows 11 Pro")]
    [InlineData("windows", "Windows Server 2022 Standard")]
    [InlineData("linux", "Ubuntu 22.04.4 LTS")]
    public async Task An_endpoint_whose_Action1_agent_was_removed_gets_its_configuration_signed_again(string platform, string osName)
    {
        var endpoint = await LinuxEndpointAsync(osName, action1AgentId: "a1-agent");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, platform));
        }

        var writer = _fixture.PatchScans();
        await writer.SweepAsync(CancellationToken.None);
        Assert.Equal(0, await EventsAsync());

        await Action1AgentAsync(string.Empty);
        await writer.SweepAsync(CancellationToken.None);
        Assert.Equal(1, await EventsAsync());
        // Once is enough while it waits for its first scan.
        await writer.SweepAsync(CancellationToken.None);
        Assert.Equal(1, await EventsAsync());

        // An Action1 agent that came and went before the first scan: the configuration lost its scans in between, so it is asked again.
        await Action1AgentAsync("a1-second");
        await writer.SweepAsync(CancellationToken.None);
        // Signed again without the scan interval, and once more with it.
        Assert.Equal(2, await EventsAsync());
        Assert.Null((await StateAsync(endpoint.Id)).State);
        await Action1AgentAsync(string.Empty);
        await writer.SweepAsync(CancellationToken.None);
        Assert.Equal(3, await EventsAsync());

        async Task Action1AgentAsync(string id)
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.InventorySnapshots.Where(i => i.EndpointId == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Action1AgentId, id));
        }

        async Task<int> EventsAsync()
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            return await db.ConfigChangeEvents.CountAsync(c => c.Scope == ConfigChangeScope.Endpoint && c.ScopeId == endpoint.Id);
        }
    }

    [Fact]
    public async Task A_first_scan_that_never_comes_opens_the_alert_once_the_endpoint_is_online_long_enough()
    {
        var endpoint = await LinuxEndpointAsync("Windows 11 Pro");
        await ConnectAsync(platform: "windows");
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        var (waiting, _) = await StateAsync(endpoint.Id);
        Assert.True(waiting!.WaitsForFirstScan);
        Assert.Equal(_fixture.Now, waiting.ScanFailingSince!.Value, TimeSpan.FromSeconds(1));

        // Off for the weekend: nothing while it is offline, and nothing in its first hours back, when the first scan is still due.
        await OnlineAsync(false);
        _fixture.Db.Time.Advance(PatchScanRules.FailingAfter + TimeSpan.FromHours(12));
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        await ConnectAsync();
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        Assert.Null(await AlertAsync());

        _fixture.Db.Time.Advance(PatchScanRules.FirstScanGrace + TimeSpan.FromMinutes(15));
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        var alert = await AlertAsync();
        Assert.Equal(AlertState.Open, alert!.State);
        Assert.Contains("no scan of its agent arrived", alert.Detail);
        Assert.Contains("Recover agent", alert.Detail);

        // Going offline or a first scan that fails does not resolve it; a scan that read the updates does.
        await OnlineAsync(false);
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        Assert.Equal(AlertState.Open, (await AlertAsync())!.State);
        await ConnectAsync();
        await ScanAsync(endpoint, [], problem: "Windows Update cannot be reached.", tool: "windows_update");
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        Assert.Equal(AlertState.Open, (await AlertAsync())!.State);
        Assert.Equal(_fixture.Now, (await StateAsync(endpoint.Id)).State!.ScanFailingSince!.Value, TimeSpan.FromSeconds(1));
        await ScanAsync(endpoint, [], tool: "windows_update");
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        Assert.Equal((AlertState.Resolved, PatchScanWriter.FreshReason), ((await AlertAsync())!.State, (await AlertAsync())!.ResolvedReason));

        async Task ConnectAsync(string? platform = null)
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.IsOnline, true).SetProperty(e => e.PublicIpSeenAt, _fixture.Now)
                .SetProperty(e => e.OsPlatform, e => platform ?? e.OsPlatform));
        }

        async Task OnlineAsync(bool online)
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsOnline, online));
        }

        async Task<Alert?> AlertAsync()
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            return await db.Alerts.AsNoTracking().SingleOrDefaultAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState);
        }
    }

    [Fact]
    public async Task An_agent_too_old_to_scan_does_not_wait_for_a_first_scan()
    {
        var endpoint = await LinuxEndpointAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.AgentVersion, "0.8.0"));
        }

        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        Assert.Null((await StateAsync(endpoint.Id)).State);
    }

    [Fact]
    public async Task An_agent_only_endpoint_gets_no_patch_state_from_a_scan()
    {
        var endpoint = await LinuxEndpointAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Tier, EndpointTier.AgentOnly));
        }

        await ScanAsync(endpoint, [Update("curl", "7.81.0-1ubuntu1.20")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        Assert.Null((await StateAsync(endpoint.Id)).State);
    }

    [Fact]
    public async Task A_scan_completes_the_requests_delivered_before_it()
    {
        var endpoint = await LinuxEndpointAsync();
        var request = new PatchScanRequest
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, RequestedByUserId = Guid.NewGuid(), RequestedByName = "Tech",
            RequestedAt = _fixture.Now, ExpiresAt = _fixture.Now.AddMinutes(15), DeliveredAt = _fixture.Now
        };
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.PatchScanRequests.Add(request);
            await db.SaveChangesAsync();
        }

        await ScanAsync(endpoint, [], requestId: request.Id);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        await using var check = _fixture.Db.DbFactory.CreateSystem();
        Assert.NotNull((await check.PatchScanRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id)).CompletedAt);
        // An empty scan without a problem is a real answer: nothing is missing.
        var (state, _) = await StateAsync(endpoint.Id);
        Assert.True(state!.IsCompliant);
        Assert.NotNull(state.ProductLastSeenAt);
    }

    [Fact]
    public async Task A_missing_updates_check_on_Linux_counts_from_the_day_Fleeto_first_saw_an_update_without_an_advisory()
    {
        var endpoint = await LinuxEndpointAsync();
        var check = await _fixture.CreateCheckAsync(new Site { Id = endpoint.SiteId, ClientId = endpoint.ClientId }, CheckType.MissingUpdates,
            warning: 1, critical: 30, name: "Old Linux updates", parameters: """{"severity":"any"}""");
        await ScanAsync(endpoint, [Update("curl", "7.81.0-1ubuntu1.20")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromDays(3));
        await ScanAsync(endpoint, [Update("curl", "7.81.0-1ubuntu1.20")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var result = await db.CheckResults.AsNoTracking().Where(r => r.EndpointId == endpoint.Id && r.CheckDefinitionId == check.Id)
            .OrderByDescending(r => r.Time).FirstAsync();
        Assert.Equal(3, result.Value);
        Assert.Contains("curl", result.Detail);
    }

    [Fact]
    public async Task Every_form_of_the_engine_rule_agrees_on_a_scanned_endpoint()
    {
        var endpoint = await LinuxEndpointAsync(RemoteSessionRules.ProxmoxOsPrefix + "8.2.4");
        await ScanAsync(endpoint, [Update("pve-manager", "8.2.7")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var row = await PatchEngines.Query(db, true).SingleAsync(r => r.EndpointId == endpoint.Id);
        Assert.Equal(EndpointPatchEngine.Fleeto, row.Engine);
        Assert.Equal(PatchEngine.Fleeto, (await StateAsync(endpoint.Id)).State!.Engine);
    }

    [Fact]
    public async Task A_Windows_scan_names_its_own_severity_CVEs_release_and_update_type()
    {
        var endpoint = await LinuxEndpointAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.OsPlatform, "windows").SetProperty(e => e.OsName, "Windows Server 2022 Standard"));
        }

        var cumulative = new PatchScanUpdate("a:201", "2026-10 Cumulative Update for Windows Server 2022 (KB5031354)", string.Empty, string.Empty, false,
            string.Empty, string.Empty, "Critical", false, false, "Security Updates", ["KB5031354"], new DateTime(2026, 10, 14, 17, 0, 0, DateTimeKind.Utc),
            ["CVE-2026-21001"], 812_000_000, Downloaded: true);
        var defender = new PatchScanUpdate("b:1", "Security Intelligence Update for Microsoft Defender Antivirus", string.Empty, string.Empty, false,
            string.Empty, string.Empty, string.Empty, false, false, "Definition Updates");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.PatchScans.Add(new PatchScan
            {
                Id = Guid.CreateVersion7(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, AgentScanId = Guid.NewGuid(), ReceivedAt = _fixture.Now,
                Tool = "windows_update", Source = "microsoft_update", UpdateCount = 2, AgentVersion = PatchScanRules.MinimumAgentVersion,
                UpdatesJson = PatchScanRules.Serialize([cumulative, defender])
            });
            await db.SaveChangesAsync();
        }

        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        var (state, missing) = await StateAsync(endpoint.Id);
        Assert.Equal(("windows_update", "microsoft_update"), (state!.ScanTool, state.ScanSource));
        Assert.Equal((1, 1), (state.MissingCritical, state.MissingOther));
        var row = missing.Single(u => u.ExternalUpdateId == "a:201");
        Assert.Equal(("KB5031354", PatchSeverity.Critical, "Security Updates"), (row.KbNumber, row.Severity, row.UpdateType));
        Assert.Equal(["CVE-2026-21001"], row.Cves);
        Assert.Equal(new DateOnly(2026, 10, 14), row.ReleaseDate);
        Assert.Equal((812_000_000L, true), (row.SizeBytes!.Value, row.Downloaded));
        Assert.Equal("Definition Updates", missing.Single(u => u.ExternalUpdateId == "b:1").UpdateType);
    }

    private async Task<(PatchDeployment Deployment, Job Job)> FleetoDeploymentAsync(Endpoint endpoint, bool autoReboot = false)
    {
        var user = await _fixture.Db.CreateUserAsync(Core.Entities.FleetoRoles.Technician);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var deployment = new PatchDeployment
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, BatchId = Guid.NewGuid(), Engine = PatchEngine.Fleeto, Scope = PatchDeploymentScope.AllMissing,
            State = PatchDeploymentState.Running, RequestedByUserId = user.Id, RequestedByName = "Tess", RequestedAt = _fixture.Now,
            FollowUntil = _fixture.Now.AddDays(1), AutoReboot = autoReboot
        };
        var target = new PatchDeploymentTarget { Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, Hostname = endpoint.Hostname, UpdatedAt = _fixture.Now };
        deployment.Targets.Add(target);
        db.PatchDeployments.Add(deployment);
        await db.SaveChangesAsync();
        var job = new Job
        {
            Id = Guid.NewGuid(), ClientId = endpoint.ClientId, EndpointId = endpoint.Id, BatchId = deployment.BatchId, Type = JobType.PatchInstall,
            ScriptName = PatchRules.InstallJobName, CreatedAt = _fixture.Now, ValidUntil = _fixture.Now.AddDays(1), InitiatedByUserId = user.Id,
            InitiatedByName = "Tess", PatchDeploymentId = deployment.Id, PatchDeploymentTargetId = target.Id
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        // Signed as the signer would: a queued job carries its payload and signature.
        await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Queued).SetProperty(j => j.Payload, new byte[] { 1 }).SetProperty(j => j.Signature, new byte[] { 2 })
            .SetProperty(j => j.SigningKeyId, "test").SetProperty(j => j.SignedAt, _fixture.Now).SetProperty(j => j.DeliveredAt, _fixture.Now));
        await db.PatchDeploymentTargets.Where(t => t.Id == target.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.JobId, job.Id));
        return (deployment, job);
    }

    [Fact]
    public async Task A_deployment_by_Fleeto_follows_its_job_and_reads_the_updates_and_the_restart_from_its_output()
    {
        var endpoint = await LinuxEndpointAsync();
        var (deployment, job) = await FleetoDeploymentAsync(endpoint);

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(PatchDeploymentTargetState.Pending, (await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.DeploymentId == deployment.Id)).State);
            var output = "Reading package lists...\n" +
                         "fleeto-patch: installed libssl3:amd64 libssl3 3.0.13-0ubuntu3.5\n" +
                         "fleeto-patch: failed curl:amd64 curl 8.5.0-2ubuntu10.6\n" +
                         "fleeto-patch: held linux-image-generic:amd64 linux-image-generic\n" +
                         "fleeto-patch: restart required\n";
            db.JobOutputChunks.Add(new JobOutputChunk
            {
                JobId = job.Id, Stream = JobStream.Stdout, Sequence = 0, ClientId = endpoint.ClientId, Data = System.Text.Encoding.UTF8.GetBytes(output),
                ReceivedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Failed).SetProperty(j => j.Result, JobResult.Exited).SetProperty(j => j.ExitCode, 1)
                .SetProperty(j => j.CompletedAt, _fixture.Now).SetProperty(j => j.OutputState, JobOutputState.Complete));
        }

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var target = await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.DeploymentId == deployment.Id);
            Assert.Equal((PatchDeploymentTargetState.Failed, PatchTargetRestart.Required), (target.State, target.Restart));
            // The message counts the updates that failed rather than repeating the error of the job (decided 2026-11-30).
            Assert.Equal("1 of 3 updates could not be installed. The output of the job says why.", target.Message);
            var steps = await db.PatchDeploymentSteps.AsNoTracking().Where(s => s.TargetId == target.Id).OrderBy(s => s.Position).ToListAsync();
            Assert.Equal(["Succeeded", "Failed", "Held"], steps.Select(s => s.Status));
            Assert.Equal("libssl3 3.0.13-0ubuntu3.5", steps[0].Details);
            var done = await db.PatchDeployments.AsNoTracking().SingleAsync(d => d.Id == deployment.Id);
            Assert.Equal(PatchDeploymentState.Completed, done.State);
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == Core.Interfaces.AuditActions.PatchDeploymentCompleted && a.TargetId == deployment.Id.ToString()));
        }
    }

    [Fact]
    public async Task A_restart_the_user_postponed_shows_while_the_job_waits_and_becomes_steps_after_it()
    {
        var endpoint = await LinuxEndpointAsync();
        var (deployment, job) = await FleetoDeploymentAsync(endpoint, autoReboot: true);
        var lines = "fleeto-patch: installed libssl3:amd64 libssl3 3.0.13-0ubuntu3.5\n" +
                    "fleeto-patch: restart restarting\n" +
                    "fleeto-patch: restart waiting 2026-11-30T14:15:00Z 105\n";
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.JobOutputChunks.Add(new JobOutputChunk
            {
                JobId = job.Id, Stream = JobStream.Stdout, Sequence = 0, ClientId = endpoint.ClientId, Data = System.Text.Encoding.UTF8.GetBytes(lines),
                ReceivedAt = _fixture.Now
            });
            db.JobOutputChunks.Add(new JobOutputChunk
            {
                JobId = job.Id, Stream = JobStream.Stdout, Sequence = 1, ClientId = endpoint.ClientId,
                Data = System.Text.Encoding.UTF8.GetBytes("fleeto-patch: restart postponed 30 2026-11-30T14:45:00Z 75\n"), ReceivedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Running).SetProperty(j => j.StartedAt, _fixture.Now));
        }

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var target = await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.DeploymentId == deployment.Id);
            Assert.Equal((PatchDeploymentTargetState.Running, PatchTargetRestart.Restarted, true), (target.State, target.Restart, target.RestartPostponed));
            Assert.Equal(new DateTime(2026, 11, 30, 14, 45, 0, DateTimeKind.Utc), target.RestartDueAt);
            Assert.Equal(75, target.RestartPostponeLeftMinutes);

            db.JobOutputChunks.Add(new JobOutputChunk
            {
                JobId = job.Id, Stream = JobStream.Stdout, Sequence = 2, ClientId = endpoint.ClientId,
                Data = System.Text.Encoding.UTF8.GetBytes("fleeto-patch: restart no-answer\nThe endpoint restarted at 2026-11-30T14:47:10Z.\n"),
                ReceivedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Succeeded).SetProperty(j => j.Result, JobResult.Exited).SetProperty(j => j.ExitCode, 0)
                .SetProperty(j => j.CompletedAt, _fixture.Now).SetProperty(j => j.OutputState, JobOutputState.Complete));
        }

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var target = await db.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.DeploymentId == deployment.Id);
            Assert.Equal((PatchDeploymentTargetState.Succeeded, PatchTargetRestart.Restarted), (target.State, target.Restart));
            Assert.Null(target.RestartDueAt);
            Assert.False(target.RestartPostponed);
            var steps = await db.PatchDeploymentSteps.AsNoTracking().Where(s => s.TargetId == target.Id).OrderBy(s => s.Position).ToListAsync();
            Assert.Equal([("Install", "Succeeded"), ("Restart", "Postponed"), ("Restart", "Restarting")], steps.Select(s => (s.Operation, s.Status)));
            Assert.Contains("by 30 minutes", steps[1].Details);
            Assert.Contains("1 h 15 min left to postpone", steps[1].Details);
        }
    }

    [Fact]
    public async Task A_deployment_by_Fleeto_is_never_handed_to_Action1_and_one_whose_job_expired_ends_unknown()
    {
        var endpoint = await LinuxEndpointAsync();
        var (deployment, job) = await FleetoDeploymentAsync(endpoint);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Expired).SetProperty(j => j.CompletedAt, _fixture.Now));
        }

        await _fixture.FleetoDeployments().FollowAsync(CancellationToken.None);

        await using var check = _fixture.Db.DbFactory.CreateSystem();
        var target = await check.PatchDeploymentTargets.AsNoTracking().SingleAsync(t => t.DeploymentId == deployment.Id);
        Assert.Equal(PatchDeploymentTargetState.Unknown, target.State);
        Assert.Contains("not online", target.Message);
        var done = await check.PatchDeployments.AsNoTracking().SingleAsync(d => d.Id == deployment.Id);
        Assert.Equal((PatchDeploymentState.Completed, string.Empty), (done.State, done.ExternalDeploymentId));
    }

    [Fact]
    public async Task Scans_that_keep_failing_open_the_alert_after_two_days_and_going_offline_does_not_resolve_it()
    {
        var endpoint = await LinuxEndpointAsync();
        await ScanAsync(endpoint, [Update("curl", "7.81.0-1ubuntu1.20")]);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        await ScanAsync(endpoint, [], problem: "The WSUS server cannot be reached (0x80240438).");
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        Assert.Equal(0, await OpenAsync());

        _fixture.Db.Time.Advance(PatchScanRules.FailingAfter + TimeSpan.FromHours(1));
        await OnlineAsync(false);
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        Assert.Equal(0, await OpenAsync());
        await OnlineAsync(true);
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        Assert.Equal(1, await OpenAsync());

        await OnlineAsync(false);
        await _fixture.PatchScans().SweepAsync(CancellationToken.None);
        Assert.Equal(1, await OpenAsync());

        await OnlineAsync(true);
        await ScanAsync(endpoint, []);
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);
        Assert.Equal(0, await OpenAsync());

        async Task OnlineAsync(bool online)
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsOnline, online));
        }

        async Task<int> OpenAsync()
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            return await db.Alerts.CountAsync(a => a.EndpointId == endpoint.Id && a.Kind == AlertKind.PatchState && a.State != AlertState.Resolved);
        }
    }

    [Fact]
    public async Task A_feature_update_is_listed_and_never_counts_as_a_missing_update()
    {
        var endpoint = await LinuxEndpointAsync("Windows Server 2022 Standard");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.OsPlatform, "windows"));
        }

        var check = await _fixture.CreateCheckAsync(new Site { Id = endpoint.SiteId, ClientId = endpoint.ClientId }, CheckType.MissingUpdates, 14, 30);
        await ScanAsync(endpoint,
            [Update("Windows Server 2025", "") with { Classification = "Upgrades", IsFeatureUpdate = true, ReleasedAt = _fixture.Now.AddDays(-300) }],
            tool: "windows_update");
        await _fixture.PatchScans().ProcessAsync(CancellationToken.None);

        var (state, missing) = await StateAsync(endpoint.Id);
        Assert.True(Assert.Single(missing).IsFeatureUpdate);
        Assert.True(state!.IsCompliant);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(0, (await read.CheckResults.AsNoTracking().SingleAsync(r => r.EndpointId == endpoint.Id && r.CheckDefinitionId == check.Id)).Value);
    }

    [Fact]
    public async Task Many_waiting_scans_of_one_endpoint_are_done_in_one_pass_and_one_that_cannot_be_stored_holds_back_no_other()
    {
        var busy = await LinuxEndpointAsync();
        var broken = await LinuxEndpointAsync();
        var other = await LinuxEndpointAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.PatchScans.Where(s => s.ProcessedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.ProcessedAt, _fixture.Now));
            for (var i = 0; i < PatchScanWriter.BatchSize + 20; i++)
            {
                db.PatchScans.Add(new PatchScan
                {
                    Id = Guid.CreateVersion7(), ClientId = busy.ClientId, EndpointId = busy.Id, AgentScanId = Guid.NewGuid(),
                    ReceivedAt = _fixture.Now.AddMinutes(-60).AddSeconds(i), Tool = "apt", UpdatesJson = "[]", AgentVersion = PatchScanRules.MinimumAgentVersion
                });
            }

            await db.SaveChangesAsync();
        }

        await ScanAsync(busy, [Update("newest", "2.0")]);
        await ScanAsync(broken, [Update("refused", "2.0")]);
        await ScanAsync(other, [Update("tzdata", "2024a")]);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
#pragma warning disable EF1002 // The id of this test.
            await db.Database.ExecuteSqlRawAsync($"""
                CREATE FUNCTION test_refuse_scan() RETURNS trigger LANGUAGE plpgsql AS $f$
                BEGIN IF NEW."EndpointId" = '{broken.Id}' THEN RAISE EXCEPTION 'refused' USING ERRCODE = '22001'; END IF; RETURN NEW; END $f$;
                CREATE TRIGGER test_refuse_scan BEFORE INSERT ON "EndpointMissingUpdates" FOR EACH ROW EXECUTE FUNCTION test_refuse_scan();
                """);
#pragma warning restore EF1002
        }

        try
        {
            Assert.Equal(3, await _fixture.PatchScans().ProcessAsync(CancellationToken.None));
        }
        finally
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER test_refuse_scan ON "EndpointMissingUpdates"; DROP FUNCTION test_refuse_scan();""");
        }

        Assert.Equal("newest", Assert.Single((await StateAsync(busy.Id)).Missing).Name);
        Assert.Null((await StateAsync(broken.Id)).State);
        Assert.Equal("tzdata", Assert.Single((await StateAsync(other.Id)).Missing).Name);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.False(await read.PatchScans.AnyAsync(s => s.ProcessedAt == null));
        Assert.Equal(0, await _fixture.PatchScans().ProcessAsync(CancellationToken.None));
    }
}
