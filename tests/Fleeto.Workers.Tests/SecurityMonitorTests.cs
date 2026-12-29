using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Settings;
using Fleeto.Workers.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// The security monitor in the workers (0.7.0, step 2): an attack opens one incident and blocks the address, a repeat counts up
/// instead of opening another, a block lasts longer every time, a scanner Fleeto blocked by itself is not sent to every inbox,
/// a network a user signed in from is never blocked, automatic blocking can be switched off, and a quiet incident resolves.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class SecurityMonitorTests
{
    private const string Attacker = "81.2.69.160/32";
    private readonly WorkersFixture _fixture;

    public SecurityMonitorTests(WorkersFixture fixture) => _fixture = fixture;

    private SecurityMonitorService Service() =>
        new(_fixture.Db.DbFactory, _fixture.Settings(), _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<SecurityMonitorService>.Instance);

    private async Task<string> ResetAsync()
    {
        // The audit log is append-only: entries of other tests leave the hour the monitor reads.
        _fixture.Db.Time.Advance(TimeSpan.FromHours(2));
        var recipient = $"security-{Guid.NewGuid():N}@example.com";
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.SecuritySignals.ExecuteDeleteAsync();
        await db.SecurityIncidents.ExecuteDeleteAsync();
        await db.IpBlocks.ExecuteDeleteAsync();
        await db.IpAllows.ExecuteDeleteAsync();
        await db.UserSignInNetworks.ExecuteDeleteAsync();
        await db.NotificationChannels.Where(c => c.SecurityIncidents).ExecuteUpdateAsync(s => s.SetProperty(c => c.Enabled, false));
        db.NotificationChannels.Add(new NotificationChannel
        {
            Id = Guid.NewGuid(), Name = "Security " + recipient[9..17], Recipients = recipient, SecurityIncidents = true, CreatedAt = _fixture.Now,
            UpdatedAt = _fixture.Now
        });
        await db.SaveChangesAsync();
        await _fixture.Settings().SetAsync(SettingKeys.SecurityMonitor, new SecurityMonitorSettings(), encrypted: false, userId: null);
        return recipient;
    }

    private async Task SignalAsync(SecuritySignalKind kind, int count, string network = Attacker)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.SecuritySignals.Add(new SecuritySignal { Minute = _fixture.Now.AddMinutes(-1), Component = "web", Kind = kind, Network = network, Count = count });
        await db.SaveChangesAsync();
    }

    private async Task<int> EmailsAsync(string recipient, string category)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.OutboxEmails.CountAsync(e => e.ToAddress == recipient && e.Category == category);
    }

    [Fact]
    public async Task A_brute_force_opens_one_incident_blocks_the_address_and_blocks_longer_when_it_comes_back()
    {
        var recipient = await ResetAsync();
        var service = Service();
        await SignalAsync(SecuritySignalKind.SignInFailed, SecurityRules.BruteForceAttempts);
        await service.EvaluateAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
        await service.EvaluateAsync(CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var incident = await db.SecurityIncidents.SingleAsync();
            Assert.Equal((SecurityIncidentKind.BruteForce, Attacker, (DateTime?)null), (incident.Kind, incident.Network, incident.ResolvedAt));
            Assert.Contains("Fleeto blocked the address until", incident.Detail);
            var block = await db.IpBlocks.SingleAsync();
            Assert.Equal((Attacker, IpBlockSource.Automatic, 1), (block.Network, block.Source, block.Times));
            Assert.InRange((block.ExpiresAt!.Value - block.CreatedAt) - TimeSpan.FromHours(1), TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1));
            Assert.Equal(1, await db.AuditEntries.CountAsync(a => a.Action == AuditActions.IpBlockCreated && a.ActorId == "security-monitor"));
        }

        Assert.Equal(1, await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened));

        // The block ended and the attack comes back: the same incident counts on, the block lasts a day.
        _fixture.Db.Time.Advance(TimeSpan.FromHours(2));
        await SignalAsync(SecuritySignalKind.SignInFailed, SecurityRules.BruteForceAttempts * 2);
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(SecurityRules.BruteForceAttempts * 2, (await db.SecurityIncidents.SingleAsync()).Count);
            var block = await db.IpBlocks.SingleAsync();
            Assert.Equal(2, block.Times);
            Assert.InRange((block.ExpiresAt!.Value - block.CreatedAt) - TimeSpan.FromHours(24), TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1));
        }

        Assert.Equal(1, await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened));

        // Quiet for a day: the incident resolves.
        _fixture.Db.Time.Advance(SecurityRules.QuietPeriod + TimeSpan.FromMinutes(1));
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.NotNull((await db.SecurityIncidents.SingleAsync()).ResolvedAt);
        }
    }

    [Fact]
    public async Task A_scanner_blocked_by_itself_is_not_sent_but_one_that_could_not_be_blocked_is()
    {
        var recipient = await ResetAsync();
        await SignalAsync(SecuritySignalKind.SensitivePath, 1);
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var block = await db.IpBlocks.SingleAsync();
            Assert.InRange((block.ExpiresAt!.Value - block.CreatedAt) - TimeSpan.FromHours(24), TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1));
            Assert.Equal(SecurityIncidentKind.Scanner, (await db.SecurityIncidents.SingleAsync()).Kind);
        }

        Assert.Equal(0, await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened));

        // The same scan from the network a user signed in from: reported, not blocked.
        recipient = await ResetAsync();
        var user = await _fixture.Db.CreateUserAsync(FleetoRoles.Technician);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.UserSignInNetworks.Add(new UserSignInNetwork { UserId = user.Id, Network = "81.2.69.0/24", FirstSeen = _fixture.Now.AddDays(-3), LastSeen = _fixture.Now.AddDays(-1) });
            await db.SaveChangesAsync();
        }

        await SignalAsync(SecuritySignalKind.SensitivePath, 1);
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Empty(await db.IpBlocks.ToListAsync());
            Assert.Contains("Not blocked: a user signed in from its network", (await db.SecurityIncidents.SingleAsync()).Detail);
        }

        Assert.Equal(1, await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened));
    }

    [Theory]
    [InlineData(EndpointTier.Managed, false)]
    [InlineData(EndpointTier.AgentOnly, true)]
    public async Task Only_the_network_of_a_managed_endpoint_is_never_blocked(EndpointTier tier, bool blocked)
    {
        await ResetAsync();
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, tier, "SRV-NET");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.PublicIpAddress, "81.2.77.10")
                .SetProperty(e => e.PublicIpSeenAt, _fixture.Now));
        }

        await SignalAsync(SecuritySignalKind.SensitivePath, 1, "81.2.77.10/32");
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(blocked, await db.IpBlocks.AnyAsync());
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteDeleteAsync();
        }
    }

    [Theory]
    [InlineData("81.2.76.33/32")]
    [InlineData("2a01:4f8:aa:bb::/64")]
    public async Task A_probe_a_browser_sent_for_another_web_site_is_reported_but_never_blocks_the_visitor(string network)
    {
        await ResetAsync();
        // What web writes for one <img src="https://fqdn/.env"> on another web site, from a visitor who never signed in.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.SecuritySignals.Add(new SecuritySignal
            {
                Minute = _fixture.Now.AddMinutes(-1), Component = "web", Kind = SecuritySignalKind.SensitivePath, Network = network,
                Subject = SecuritySignal.CrossSiteSubject, Count = 1
            });
            await db.SaveChangesAsync();
        }

        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Empty(await db.IpBlocks.ToListAsync());
            var incident = await db.SecurityIncidents.SingleAsync();
            Assert.Equal((SecurityIncidentKind.Scanner, network, (DateTime?)null), (incident.Kind, incident.Network, incident.BlockedUntil));
            Assert.Contains("on behalf of another web site", incident.Detail);
        }

        // The same probe sent directly blocks the address.
        await SignalAsync(SecuritySignalKind.SensitivePath, 1, network);
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var block = await db.IpBlocks.SingleAsync();
            Assert.Equal((network, IpBlockSource.Automatic), (block.Network, block.Source));
        }
    }

    [Fact]
    public async Task Nothing_is_blocked_while_automatic_blocking_is_off_or_the_address_is_allowed()
    {
        await ResetAsync();
        await _fixture.Settings().SetAsync(SettingKeys.SecurityMonitor, new SecurityMonitorSettings(AutomaticBlocking: false), encrypted: false, userId: null);
        await SignalAsync(SecuritySignalKind.ApiKeyInvalid, SecurityRules.ApiKeyFailures);
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Empty(await db.IpBlocks.ToListAsync());
            Assert.Contains("automatic blocking is off", (await db.SecurityIncidents.SingleAsync()).Detail);
        }

        await ResetAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.IpAllows.Add(new IpAllow { Id = Guid.NewGuid(), Network = "81.2.69.0/24", Description = "office", CreatedAt = _fixture.Now, CreatedByName = "t" });
            await db.SaveChangesAsync();
        }

        await SignalAsync(SecuritySignalKind.ApiKeyInvalid, SecurityRules.ApiKeyFailures);
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Empty(await db.IpBlocks.ToListAsync());
            Assert.Contains("it is an allowed address", (await db.SecurityIncidents.SingleAsync()).Detail);
        }
    }

    private async Task SignalsAsync(SecuritySignalKind kind, IEnumerable<string> networks, string? subject = null, int count = 1)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.SecuritySignals.AddRange(networks.Select(n => new SecuritySignal
        {
            Minute = _fixture.Now.AddMinutes(-1), Component = "web", Kind = kind, Network = n, Subject = subject, Count = count
        }));
        await db.SaveChangesAsync();
    }

    private static IEnumerable<string> Networks64(string prefix, int first, int count) =>
        Enumerable.Range(first, count).Select(i => $"{prefix}:{i:x}::/64");

    [Fact]
    public async Task Many_networks_of_one_48_become_one_block_of_the_whole_48()
    {
        await ResetAsync();
        var service = Service();
        await SignalsAsync(SecuritySignalKind.SensitivePath, Networks64("2a01:4f8:c0", 1, 5));
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(5, await db.IpBlocks.CountAsync());
            Assert.All(await db.IpBlocks.ToListAsync(), b => Assert.EndsWith("/64", b.Network));
        }

        // The rest of the /48 joins in, and another /48 only a little.
        await SignalsAsync(SecuritySignalKind.SensitivePath, [.. Networks64("2a01:4f8:c0", 6, 300), .. Networks64("2a01:4f8:c1", 1, 3)]);
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var blocks = await db.IpBlocks.ToListAsync();
            var whole = Assert.Single(blocks, b => b.Network.StartsWith("2a01:4f8:c0:", StringComparison.Ordinal));
            Assert.Equal(("2a01:4f8:c0::/48", IpBlockSource.Automatic, 1), (whole.Network, whole.Source, whole.Times));
            Assert.InRange((whole.ExpiresAt!.Value - whole.CreatedAt) - TimeSpan.FromHours(24), TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1));
            Assert.Equal(3, blocks.Count(b => b.Network.StartsWith("2a01:4f8:c1:", StringComparison.Ordinal)));
        }

        // Another network of the blocked /48 takes no block of its own.
        await SignalsAsync(SecuritySignalKind.SensitivePath, Networks64("2a01:4f8:c0", 1000, 1));
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(4, await db.IpBlocks.CountAsync());
            Assert.Contains("2a01:4f8:c0::/48", (await db.SecurityIncidents.SingleAsync(i => i.Network == "2a01:4f8:c0:3e8::/64")).Detail);
        }
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("sign-in")]
    [InlineData("endpoint")]
    public async Task A_48_that_holds_a_network_to_keep_free_is_never_blocked_whole_and_takes_a_limited_share(string kind)
    {
        await ResetAsync();
        const string free = "2a01:4f8:c2:ffff::/64";
        Guid? endpointId = null;
        var service = Service();
        // The networks to keep free are remembered for ten minutes; this one appears after that reading.
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            if (kind == "allow")
            {
                db.IpAllows.Add(new IpAllow { Id = Guid.NewGuid(), Network = free, Description = "office", CreatedAt = _fixture.Now, CreatedByName = "t" });
            }
            else if (kind == "sign-in")
            {
                var user = await _fixture.Db.CreateUserAsync(FleetoRoles.Technician);
                db.UserSignInNetworks.Add(new UserSignInNetwork { UserId = user.Id, Network = free, FirstSeen = _fixture.Now.AddDays(-3), LastSeen = _fixture.Now });
            }
            else
            {
                var (_, site) = await _fixture.CreateClientAndSiteAsync();
                var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-V6");
                endpointId = endpoint.Id;
                await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.PublicIpAddress, "2a01:4f8:c2:ffff::10").SetProperty(e => e.PublicIpSeenAt, _fixture.Now));
            }

            await db.SaveChangesAsync();
        }

        await SignalsAsync(SecuritySignalKind.SensitivePath, Networks64("2a01:4f8:c2", 1, 400));
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var blocks = await db.IpBlocks.Select(b => b.Network).ToListAsync();
            Assert.All(blocks, b => Assert.EndsWith("/64", b));
            Assert.DoesNotContain(free, blocks);
            Assert.InRange(blocks.Count, 16, 256);
            if (endpointId is { } id)
            {
                await db.Endpoints.Where(e => e.Id == id).ExecuteDeleteAsync();
            }
        }
    }

    [Fact]
    public async Task One_48_never_uses_up_the_automatic_blocks_of_the_instance()
    {
        await ResetAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.IpBlocks.AddRange(Networks64("2a01:4f8:c3", 1, SecurityRules.MaxAutomaticBlocks).Select(n => new IpBlock
            {
                Id = Guid.NewGuid(), Network = n, Source = IpBlockSource.Automatic, Reason = "t", CreatedAt = _fixture.Now,
                ExpiresAt = _fixture.Now.AddHours(24), CreatedByName = "Security monitor", Times = 1
            }));
            await db.SaveChangesAsync();
        }

        // The pass that puts the /48 in their place may judge the other attacker before that; the next one, a minute later, has room.
        await SignalsAsync(SecuritySignalKind.SensitivePath, ["2a01:4f8:c3:ffff::/64", Attacker]);
        await Service().EvaluateAsync(CancellationToken.None);
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(["2a01:4f8:c3::/48", Attacker], await db.IpBlocks.Select(b => b.Network).OrderBy(n => n == Attacker).ToListAsync());
        }
    }

    [Theory]
    [InlineData(SecuritySignalKind.SensitivePath, SecuritySignal.CrossSiteSubject, 1)]
    [InlineData(SecuritySignalKind.ApiKeyInvalid, null, SecurityRules.ApiKeyFailures)]
    public async Task Many_attacking_networks_send_a_few_notifications_and_one_that_says_there_are_more(SecuritySignalKind kind, string? subject, int count)
    {
        var recipient = await ResetAsync();
        var service = Service();
        await SignalsAsync(kind, Networks64("2a01:4f8:c4", 1, 200), subject, count);
        await service.EvaluateAsync(CancellationToken.None);
        Assert.InRange(await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened), 2, 11);

        // More of them in the same hour add nothing.
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(2));
        await SignalsAsync(kind, Networks64("2a01:4f8:c5", 1, 200), subject, count);
        await service.EvaluateAsync(CancellationToken.None);
        Assert.InRange(await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened), 2, 11);

        // Another kind of incident still arrives.
        await SignalAsync(SecuritySignalKind.SignInFailed, SecurityRules.BruteForceAttempts);
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.True(await db.OutboxEmails.AnyAsync(e => e.ToAddress == recipient && e.Subject.Contains("81.2.69.160")));
        }

        // What was not announced is not announced as resolved either.
        _fixture.Db.Time.Advance(SecurityRules.QuietPeriod + TimeSpan.FromMinutes(1));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.NotificationChannels.Where(c => c.Recipients == recipient).ExecuteUpdateAsync(s => s.SetProperty(c => c.NotifyOnResolve, true));
        }

        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.False(await db.SecurityIncidents.AnyAsync(i => i.ResolvedAt == null));
        }

        Assert.InRange(await EmailsAsync(recipient, SecurityMonitorService.CategoryResolved), 1, 12);
    }

    [Fact]
    public async Task The_number_of_open_incidents_of_one_kind_is_limited()
    {
        await ResetAsync();
        await SignalsAsync(SecuritySignalKind.SensitivePath, Networks64("2a01:4f8:c6", 1, 1200), SecuritySignal.CrossSiteSubject);
        await Service().EvaluateAsync(CancellationToken.None);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.InRange(await db.SecurityIncidents.CountAsync(), 100, 501);
        Assert.Contains("1200", (await db.SecurityIncidents.SingleAsync(i => i.Network == null)).Detail);
    }

    [Fact]
    public async Task A_page_that_makes_a_browser_break_off_tls_connections_blocks_and_mails_nobody()
    {
        var recipient = await ResetAsync();
        await SignalAsync(SecuritySignalKind.TlsHandshakeFailed, SecurityRules.AgentPortFailures * 5);
        await Service().EvaluateAsync(CancellationToken.None);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Empty(await db.IpBlocks.ToListAsync());
        Assert.Equal(SecurityIncidentKind.AgentPortAttack, (await db.SecurityIncidents.SingleAsync()).Kind);
        Assert.Equal(0, await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened));
    }

    [Fact]
    public async Task A_privilege_change_in_the_audit_log_is_reported_once()
    {
        var recipient = await ResetAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.AuditEntries.Add(new AuditEntry
            {
                Time = _fixture.Now.AddMinutes(-2), ActorType = AuditActorType.User, ActorId = Guid.NewGuid().ToString(), ActorName = "Sam",
                Action = AuditActions.ApiKeyCreated, TargetType = "ApiKey", TargetId = Guid.NewGuid().ToString(), IpAddress = "81.2.69.7"
            });
            await db.SaveChangesAsync();
        }

        var service = Service();
        await service.EvaluateAsync(CancellationToken.None);
        _fixture.Db.Time.Advance(TimeSpan.FromMinutes(1));
        await service.EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var incident = await db.SecurityIncidents.SingleAsync(i => i.Kind == SecurityIncidentKind.PrivilegeChange);
            Assert.Equal("Sam created an API key", incident.Title);
            Assert.Empty(await db.IpBlocks.ToListAsync());
        }

        Assert.Equal(1, await EmailsAsync(recipient, SecurityMonitorService.CategoryOpened));
    }

    [Fact]
    public async Task One_unreadable_or_future_audit_entry_never_stops_the_monitor()
    {
        await ResetAsync();
        AuditEntry Entry(string action, string details, DateTime time, string name) => new()
        {
            Time = time, ActorType = AuditActorType.User, ActorId = Guid.NewGuid().ToString(), ActorName = name, Action = action, TargetType = "X",
            TargetId = Guid.NewGuid().ToString(), DetailsJson = details, IpAddress = "81.2.69.7"
        };
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var details in new[] { """{"Endpoints":"x"}""", """{"Endpoints":1.5}""", """{"Endpoints":null}""", "[1]", "1", "null" })
            {
                db.AuditEntries.Add(Entry(AuditActions.JobBatchStarted, details, _fixture.Now.AddMinutes(-3), "Tess"));
            }

            db.AuditEntries.Add(Entry(AuditActions.ApiKeyCreated, "{}", _fixture.Now.AddMinutes(90), "Future"));
            db.AuditEntries.Add(Entry(AuditActions.ApiKeyCreated, "{}", _fixture.Now.AddMinutes(-2), "Sam"));
            await db.SaveChangesAsync();
        }

        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var incident = await db.SecurityIncidents.SingleAsync(i => i.Kind == SecurityIncidentKind.PrivilegeChange);
            Assert.Equal("Sam created an API key", incident.Title);
        }

        // Leaves nothing behind for the next test: the clock passes the entry of the future too.
        _fixture.Db.Time.Advance(TimeSpan.FromHours(1));
    }

    [Theory]
    [InlineData("81.2.78.10", "81.2.78.200/32", true)]
    [InlineData("2a01:4f8:ab:1::5", "2a01:4f8:ab:1::/64", true)]
    [InlineData("81.2.78.10", "81.2.79.10/32", false)]
    public async Task The_network_of_an_endpoint_that_is_online_is_kept_free_however_long_its_session_lasts(string address, string attacker, bool free)
    {
        await ResetAsync();
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-LONG");
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.PublicIpAddress, address)
                .SetProperty(e => e.PublicIpSeenAt, _fixture.Now.AddDays(-60)).SetProperty(e => e.IsOnline, true));
        }

        await SignalAsync(SecuritySignalKind.SensitivePath, 1, attacker);
        await Service().EvaluateAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(free, !await db.IpBlocks.AnyAsync());
            await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteDeleteAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signals_counted_for_a_whole_48_block_it_unless_it_holds_a_network_to_keep_free(bool trusted)
    {
        await ResetAsync();
        if (trusted)
        {
            var user = await _fixture.CreateAdminAsync();
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            db.UserSignInNetworks.Add(new UserSignInNetwork
            {
                UserId = user.Id, Network = "2a01:4f8:cc:9::/64", FirstSeen = _fixture.Now, LastSeen = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        await SignalAsync(SecuritySignalKind.SensitivePath, 500, "2a01:4f8:cc::/48");
        await Service().EvaluateAsync(CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(trusted ? [] : ["2a01:4f8:cc::/48"], await db.IpBlocks.Select(b => b.Network).ToListAsync());
            Assert.Single(await db.SecurityIncidents.ToListAsync());
        }
    }

    [Fact]
    public async Task Signals_that_were_lost_are_reported_and_block_nobody()
    {
        await ResetAsync();
        await SignalAsync(SecuritySignalKind.Lost, 900, SecuritySignal.NoNetwork);
        await Service().EvaluateAsync(CancellationToken.None);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Null((await db.SecurityIncidents.SingleAsync()).Network);
        Assert.False(await db.IpBlocks.AnyAsync());
    }
}
