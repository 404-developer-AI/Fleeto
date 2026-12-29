using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Settings;
using Fleeto.StatusPages;
using Fleeto.Workers.StatusPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Sending the pages to the status host and measuring targets (0.9.0): only published pages leave the instance, without anything internal, the
/// answer is untrusted, and a target is down only when both places agree.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class StatusPublishTests : IAsyncLifetime
{
    private const string Domain = "uptime.example.be";
    private readonly WorkersFixture _fixture;
    private readonly FakeStatusHost _host = new();
    private readonly StatusPublishService _service;

    public StatusPublishTests(WorkersFixture fixture)
    {
        _fixture = fixture;
        _service = _fixture.StatusPublish(_host);
    }

    public async Task InitializeAsync()
    {
        await ClearAsync();
        await _fixture.Db.LoadTestLicenseAsync(1000);
        await _fixture.Settings().SetAsync(SettingKeys.StatusHost, new StatusHostSettings { Fqdn = "status.example.net", Domain = Domain }, false, null);
        await _fixture.Settings().SetAsync(SettingKeys.StatusPageLook, new StatusPageLook { Name = "Example" }, false, null);
    }

    public Task DisposeAsync() => ClearAsync();

    private async Task ClearAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.StatusPages.ExecuteDeleteAsync();
        await db.StatusSigningKeys.ExecuteDeleteAsync();
        await db.Settings.Where(s => s.Key.StartsWith("status-pages.")).ExecuteDeleteAsync();
        await db.WorkerWatermarks.Where(w => w.Name == StatusPageService.WatermarkName).ExecuteDeleteAsync();
    }

    /// <summary>Plays the status host with the rules of the real one, and answers what the test wants.</summary>
    private sealed class FakeStatusHost : HttpMessageHandler
    {
        public List<StatusMessage> Messages { get; } = [];
        public List<byte[]> Signatures { get; } = [];
        public List<byte[]> Bodies { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        /// <summary>The key it knows; a message signed with another one is refused, as the real one does.</summary>
        public byte[]? Key { get; set; }
        public string Name { get; set; } = "status.example.net";
        public List<Guid> Missing { get; set; } = [];
        public List<Measurement> Measurements { get; set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal($"https://{Name}/v1/messages", request.RequestUri!.ToString());
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            if (Key is not null && !StatusProtocol.Verify(Key, body, Convert.FromBase64String(request.Headers.GetValues(StatusProtocol.SignatureHeader).Single())))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            var message = StatusProtocol.Deserialize<StatusMessage>(body)!;
            Assert.Null(StatusMessageRules.Refuse(message, message.InstanceId, Name, new HashSet<string> { Domain }, Messages.LastOrDefault()?.SentAt, message.SentAt));
            Messages.Add(message);
            Bodies.Add(body);
            Signatures.Add(Convert.FromBase64String(request.Headers.GetValues(StatusProtocol.SignatureHeader).Single()));
            return new HttpResponseMessage(Status)
            {
                Content = new ByteArrayContent(StatusProtocol.Serialize(new StatusAnswer
                {
                    Version = "0.1.0<script>", Formats = [1], MissingPages = Missing, Measurements = Measurements
                }))
            };
        }
    }

    private sealed record Setup(Endpoint Endpoint, StatusPage Page, StatusComponent Component, StatusTarget Target);

    private async Task<Setup> PageAsync(bool published = true, bool withEndpoint = false)
    {
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-INTERNAL-NAME", EndpointClass.Server);
        var page = new StatusPage
        {
            Id = Guid.NewGuid(), ClientId = site.ClientId, Title = "Services", Path = StatusPageRules.NewPath("test"), CreatedAt = _fixture.Now,
            PublishedAt = published ? _fixture.Now : null
        };
        var component = new StatusComponent
        {
            Id = Guid.NewGuid(), StatusPageId = page.Id, ClientId = site.ClientId, Name = "Web site", AddedAt = _fixture.Now.AddDays(-1)
        };
        var target = new StatusTarget
        {
            Id = Guid.NewGuid(), StatusComponentId = component.Id, ClientId = site.ClientId, Kind = StatusTargetKind.Http, Address = "https://www.example.be/"
        };
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.StatusPages.Add(page);
        await db.SaveChangesAsync();
        db.StatusComponents.Add(component);
        await db.SaveChangesAsync();
        db.StatusTargets.Add(target);
        if (withEndpoint)
        {
            db.StatusComponentEndpoints.Add(new StatusComponentEndpoint
            {
                Id = Guid.NewGuid(), StatusComponentId = component.Id, ClientId = site.ClientId, EndpointId = endpoint.Id
            });
        }

        await db.SaveChangesAsync();
        return new Setup(endpoint, page, component, target);
    }

    private void Pass(double minutes) => _fixture.Db.Time.Advance(TimeSpan.FromMinutes(minutes));

    private Task MeasureAsync(ProbeOutcome outcome) => _fixture.StatusTargets(outcome).MeasureAsync(CancellationToken.None);

    private Task<bool> PublishAsync() => _service.PublishAsync(CancellationToken.None);

    private Task UpdateAsync() => _fixture.StatusPages().UpdateAsync(CancellationToken.None);

    private Measurement Seen(Setup setup, long id, bool up, DateTime? at = null) =>
        new() { Id = id, TargetId = setup.Target.Id, MeasuredAt = at ?? _fixture.Now, Up = up, StatusCode = up ? 200 : null };

    private async Task<StatusPeriod?> CurrentAsync(Setup setup)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.StatusPeriods.AsNoTracking().SingleOrDefaultAsync(p => p.StatusComponentId == setup.Component.Id && p.EndedAt == null);
    }

    private static PageContent Content(PageEntry entry) => StatusProtocol.Deserialize<PageContent>(System.Text.Encoding.UTF8.GetBytes(entry.Content!))!;

    [Fact]
    public async Task Only_published_pages_leave_the_instance_signed_and_without_internal_names()
    {
        var setup = await PageAsync(withEndpoint: true);
        var draft = await PageAsync(published: false);
        await MeasureAsync(ProbeOutcome.Up);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == setup.Endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsOnline, true));
        }

        await UpdateAsync();
        Assert.True(await PublishAsync());

        var message = Assert.Single(_host.Messages);
        var entry = Assert.Single(message.Pages);
        Assert.Equal((setup.Page.Id, Domain, setup.Page.Path), (entry.Id, entry.Host, entry.Path));
        Assert.Equal(setup.Target.Id, Assert.Single(message.Targets).Id);
        Assert.Equal(ComponentStatus.Working, Assert.Single(Content(entry).Components).Status);
        var body = System.Text.Encoding.UTF8.GetString(_host.Bodies[0]);
        Assert.DoesNotContain("SRV-INTERNAL-NAME", body);
        Assert.DoesNotContain(draft.Page.Path, body);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        var key = await read.StatusSigningKeys.AsNoTracking().SingleAsync();
        Assert.True(StatusProtocol.Verify(key.PublicKey, _host.Bodies[0], _host.Signatures[0]));
        var state = await _fixture.Settings().GetAsync<StatusHostState>(SettingKeys.StatusHostState);
        Assert.Equal("0.1.0script", state!.Version);
    }

    [Fact]
    public async Task Content_goes_along_when_it_changed_or_is_missed_and_the_key_stays_the_same()
    {
        var setup = await PageAsync();
        await PublishAsync();
        Pass(1);
        await PublishAsync();
        Assert.NotNull(_host.Messages[0].Pages[0].Content);
        Assert.Null(_host.Messages[1].Pages[0].Content);

        _host.Missing = [setup.Page.Id];
        await PublishAsync();
        _host.Missing = [];
        await PublishAsync();
        Assert.NotNull(_host.Messages[3].Pages[0].Content);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.StatusPages.Where(p => p.Id == setup.Page.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Title, "New title"));
        }

        await PublishAsync();
        Assert.Equal("New title", Content(_host.Messages[4].Pages[0]).Title);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(1, await read.StatusSigningKeys.CountAsync());
    }

    [Fact]
    public async Task Nothing_is_sent_without_a_license_or_during_an_announced_update_and_a_refusal_is_remembered()
    {
        await PageAsync();
        await _fixture.Settings().SetStringAsync(SettingKeys.StatusUpdateAnnouncedAt, _fixture.Now.ToString("O"), false, null);
        Assert.False(await PublishAsync());
        Pass(121);
        Assert.True(await PublishAsync());

        _host.Status = HttpStatusCode.NotFound;
        Assert.False(await PublishAsync());
        var state = await _fixture.Settings().GetAsync<StatusHostState>(SettingKeys.StatusHostState);
        Assert.Contains("does not know this instance", state!.Problem);
        Assert.NotNull(state.FailingSince);
        Assert.NotNull(state.LastSuccessAt);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Licenses.ExecuteUpdateAsync(s => s.SetProperty(l => l.IsActive, false));
        }

        var sent = _host.Messages.Count;
        Assert.False(await PublishAsync());
        Assert.Equal(sent, _host.Messages.Count);
    }

    [Theory]
    [InlineData("renewed")]
    [InlineData("unpublished")]
    [InlineData("deleted")]
    public async Task A_page_a_user_withdraws_leaves_the_status_host_also_without_a_license(string how)
    {
        var withdrawn = await PageAsync();
        var stays = await PageAsync();
        Assert.True(await PublishAsync());
        Assert.Equal(2, Assert.Single(_host.Messages).Pages.Count);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Licenses.ExecuteUpdateAsync(s => s.SetProperty(l => l.IsActive, false));
        }

        // Control: the end of the license itself sends nothing and removes nothing.
        Pass(1);
        Assert.False(await PublishAsync());
        Assert.Single(_host.Messages);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var page = db.StatusPages.Where(p => p.Id == withdrawn.Page.Id);
            _ = how switch
            {
                "renewed" => await page.ExecuteUpdateAsync(s => s.SetProperty(p => p.Path, StatusPageRules.NewPath("test"))),
                "unpublished" => await page.ExecuteUpdateAsync(s => s.SetProperty(p => p.PublishedAt, (DateTime?)null)),
                _ => await page.ExecuteUpdateAsync(s => s.SetProperty(p => p.DeletedAt, _fixture.Now).SetProperty(p => p.PublishedAt, (DateTime?)null))
            };
        }

        Pass(1);
        Assert.True(await PublishAsync());
        var message = _host.Messages[^1];
        Assert.NotEqual(StatusMessageKind.Snapshot, message.Kind);
        Assert.DoesNotContain(message.Pages, p => p.Path == withdrawn.Page.Path);
        Assert.Contains(message.Pages, p => p.Id == stays.Page.Id && p.Path == stays.Page.Path);
        Assert.All(message.Pages, p => Assert.Null(p.Content));

        // Once is enough.
        var sent = _host.Messages.Count;
        Pass(1);
        Assert.False(await PublishAsync());
        Assert.Equal(sent, _host.Messages.Count);
    }

    [Fact]
    public async Task A_target_is_down_only_when_both_places_agree_and_from_the_first_failure_on()
    {
        var setup = await PageAsync();
        await MeasureAsync(ProbeOutcome.Up);
        _host.Measurements = [Seen(setup, 1, true)];
        await PublishAsync();
        await UpdateAsync();
        Assert.Equal(ServiceStatus.Working, (await CurrentAsync(setup))!.Status);

        Pass(1);
        await MeasureAsync(ProbeOutcome.Down);
        Pass(1);
        await MeasureAsync(ProbeOutcome.Down);
        _host.Measurements = [Seen(setup, 2, true)];
        await PublishAsync();
        await UpdateAsync();
        Assert.Equal(ServiceStatus.Working, (await CurrentAsync(setup))!.Status);

        Pass(1);
        var failed = _fixture.Now;
        await MeasureAsync(ProbeOutcome.Down);
        _host.Measurements = [Seen(setup, 3, false)];
        await PublishAsync();
        await UpdateAsync();
        Assert.Equal(ServiceStatus.Working, (await CurrentAsync(setup))!.Status);

        Pass(1);
        await MeasureAsync(ProbeOutcome.Down);
        _host.Measurements = [Seen(setup, 4, false)];
        await PublishAsync();
        await UpdateAsync();
        Assert.Equal(ServiceStatus.Down, (await CurrentAsync(setup))!.Status);
        Assert.Equal(3, _host.Messages[^1].StoredMeasurement);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(1, await db.StatusEvents.CountAsync(e => e.StatusComponentId == setup.Component.Id));
            Assert.Equal(failed, (await db.StatusTargetPeriods.SingleAsync(p => p.StatusTargetId == setup.Target.Id && !p.Up
                && p.Place == StatusTargetPlace.StatusHost)).StartedAt, TimeSpan.FromMilliseconds(1));
        }

        Pass(1);
        await MeasureAsync(ProbeOutcome.Up);
        await UpdateAsync();
        Assert.Equal(ServiceStatus.Working, (await CurrentAsync(setup))!.Status);
    }

    [Fact]
    public async Task A_target_whose_measurement_fails_unexpectedly_costs_no_other_target_its_measurement()
    {
        var broken = await PageAsync();
        var other = await PageAsync();
        await _fixture.StatusTargets(target => target.Id == broken.Target.Id ? throw new UriFormatException() : new ProbeResult(ProbeOutcome.Up))
            .MeasureAsync(CancellationToken.None);

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.True((await db.StatusTargetPeriods.AsNoTracking().SingleAsync(p => p.StatusTargetId == other.Target.Id)).Up);
        // Nothing is said about the target itself: a fault of the workers is not an outage.
        Assert.False(await db.StatusTargetPeriods.AnyAsync(p => p.StatusTargetId == broken.Target.Id));
    }

    [Fact]
    public async Task What_the_status_host_measured_while_the_instance_was_away_fills_the_history()
    {
        var setup = await PageAsync();
        await MeasureAsync(ProbeOutcome.Up);
        await UpdateAsync();
        var away = _fixture.Now;
        Pass(60);
        // Down from minute 20 to 40, as the status host saw it: one measurement in 5 minutes and every change.
        _host.Measurements = [.. Enumerable.Range(1, 12).Select(i => Seen(setup, i, i is < 4 or >= 8, away.AddMinutes(i * 5)))];
        await PublishAsync();
        await UpdateAsync();

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var down = await db.StatusPeriods.AsNoTracking().SingleAsync(p => p.StatusComponentId == setup.Component.Id && p.Status == ServiceStatus.Down);
        Assert.Equal(away.AddMinutes(20), down.StartedAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal(away.AddMinutes(40), down.EndedAt!.Value, TimeSpan.FromMilliseconds(1));
        var incident = await db.StatusEvents.AsNoTracking().SingleAsync(e => e.StatusComponentId == setup.Component.Id);
        Assert.Equal((down.StartedAt, down.EndedAt), (incident.StartsAt, incident.EndsAt));
        Assert.Equal(1200, await db.StatusComponentDays.Where(d => d.StatusComponentId == setup.Component.Id).SumAsync(d => d.Down));

        // Once is enough: the next pass finds nothing left to fill.
        var count = await db.StatusPeriods.CountAsync(p => p.StatusComponentId == setup.Component.Id);
        Pass(6);
        await UpdateAsync();
        Assert.Equal(1, await db.StatusEvents.CountAsync(e => e.StatusComponentId == setup.Component.Id));
        Assert.True(await db.StatusPeriods.CountAsync(p => p.StatusComponentId == setup.Component.Id) <= count + 1);
    }

    [Fact]
    public async Task A_measurement_error_counts_neither_as_up_nor_as_down_and_leaves_the_page()
    {
        var setup = await PageAsync();
        var day = DateOnly.FromDateTime(_fixture.Now).AddDays(-3);
        var start = day.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc);
        var incident = new StatusEvent
        {
            Id = Guid.NewGuid(), StatusPageId = setup.Page.Id, ClientId = setup.Page.ClientId, StatusComponentId = setup.Component.Id,
            Kind = StatusEventKind.Incident, Title = "Web site is not reachable", StartsAt = start, EndsAt = start.AddHours(1), CreatedAt = start,
            CorrectedAt = _fixture.Now, CorrectedByUserId = Guid.NewGuid(), CorrectionComment = "Wrong address"
        };
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.StatusEvents.Add(incident);
            db.StatusComponentDays.Add(new StatusComponentDay { StatusComponentId = setup.Component.Id, ClientId = setup.Page.ClientId, Day = day, Working = 82_800, Down = 3600 });
            await db.SaveChangesAsync();
        }

        await MeasureAsync(ProbeOutcome.Up);
        await UpdateAsync();
        await PublishAsync();
        var content = Content(_host.Messages[0].Pages[0]);
        Assert.Empty(content.Events);
        Assert.Equal((82_800, 0), (content.Components[0].Days[0].Working, content.Components[0].Days[0].Down));
        Assert.Equal(100m, content.Components[0].UptimePercent);
    }

    [Fact]
    public async Task A_renewed_key_is_announced_with_the_one_before_it()
    {
        await PageAsync();
        Assert.True(await PublishAsync());
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var first = (await db.StatusSigningKeys.AsNoTracking().SingleAsync()).PublicKey;
        _host.Key = first;
        await _fixture.Settings().SetStringAsync(SettingKeys.StatusKeyRenewalAskedAt, "now", false, null);

        // The status host is out of reach at first; the new key is made once and announced when it can be.
        _host.Status = HttpStatusCode.BadGateway;
        Pass(1);
        Assert.False(await PublishAsync());
        _host.Status = HttpStatusCode.OK;
        Pass(1);
        Assert.False(await PublishAsync());
        var announced = _host.Messages[^1];
        var active = (await db.StatusSigningKeys.AsNoTracking().SingleAsync(k => k.RetiredAt == null)).PublicKey;
        Assert.Equal(2, await db.StatusSigningKeys.CountAsync());
        Assert.Equal((StatusMessageKind.KeyChanged, Convert.ToBase64String(active)), (announced.Kind, announced.NextPublicKey));
        Assert.NotEqual(first, active);

        _host.Key = active;
        Pass(1);
        Assert.True(await PublishAsync());
        Assert.Equal(StatusMessageKind.Snapshot, _host.Messages[^1].Kind);
    }

    [Fact]
    public async Task A_status_host_that_is_left_is_asked_to_remove_the_pages()
    {
        await PageAsync();
        Assert.True(await PublishAsync());
        await _fixture.Settings().SetAsync(SettingKeys.StatusHost, new StatusHostSettings(), false, null);
        await _fixture.Settings().SetStringAsync(SettingKeys.StatusHostLeft, "status.example.net", false, null);
        _host.Status = HttpStatusCode.BadGateway;
        Pass(1);
        Assert.False(await PublishAsync());
        Assert.Equal("status.example.net", await _fixture.Settings().GetStringAsync(SettingKeys.StatusHostLeft));
        _host.Status = HttpStatusCode.OK;
        Pass(1);
        Assert.False(await PublishAsync());
        Assert.Equal(StatusMessageKind.Removed, _host.Messages[^1].Kind);
        var sent = _host.Messages.Count;
        Pass(1);
        Assert.False(await PublishAsync());
        Assert.Equal(sent, _host.Messages.Count);
    }

    /// <summary>Several status hosts that were left, each with its own answer and the key it knows.</summary>
    private sealed class LeftHosts : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Host, StatusMessage Message)> Taken { get; } = [];
        public System.Collections.Concurrent.ConcurrentDictionary<string, HttpStatusCode> Status { get; } = [];
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Keys { get; } = [];
        public Task Gate { get; set; } = Task.CompletedTask;
        private int _waiting;
        public int Waiting => Volatile.Read(ref _waiting);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            Interlocked.Increment(ref _waiting);
            await Gate.WaitAsync(cancellationToken);
            if (Status.TryGetValue(host, out var status) && status != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(status);
            }

            var signature = Convert.FromBase64String(request.Headers.GetValues(StatusProtocol.SignatureHeader).Single());
            if (Keys.TryGetValue(host, out var key) && !StatusProtocol.Verify(key, body, signature))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            var message = StatusProtocol.Deserialize<StatusMessage>(body)!;
            Assert.Equal(host, message.Recipient);
            Taken.Enqueue((host, message));
            if (message.NextPublicKey is { } next)
            {
                Keys[host] = Convert.FromBase64String(next);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(StatusProtocol.Serialize(new StatusAnswer { Version = "0.1.4", Formats = [1] }))
            };
        }
    }

    private Task LeftAsync(string fqdn, DateTime? at = null) => _fixture.Settings().SetAsync(SettingKeys.StatusHostLeftFor(fqdn),
        new LeftStatusHost { Fqdn = fqdn, LeftAt = at ?? _fixture.Now }, false, null);

    [Fact]
    public async Task Every_status_host_that_was_left_loses_the_pages_and_one_that_does_not_answer_holds_up_nobody()
    {
        await PageAsync();
        await _fixture.Settings().SetAsync(SettingKeys.StatusHost, new StatusHostSettings(), false, null);
        var hosts = new LeftHosts();
        hosts.Status["dead.example.net"] = HttpStatusCode.BadGateway;
        var gate = new TaskCompletionSource();
        hosts.Gate = gate.Task;
        var service = _fixture.StatusPublish(hosts);
        // As 0.9.0 wrote it, and as it is written now.
        await _fixture.Settings().SetStringAsync(SettingKeys.StatusHostLeft, "old.example.net", false, null);
        await LeftAsync("one.example.net");
        await LeftAsync("dead.example.net");
        await LeftAsync("two.example.net");

        var run = service.PublishAsync(CancellationToken.None);
        // All at the same time: none waits for the answer of another.
        Assert.True(await UntilAsync(() => hosts.Waiting == 4));
        gate.SetResult();
        await run;
        Assert.Equal(["old.example.net", "one.example.net", "two.example.net"], hosts.Taken.Select(t => t.Host).Order());
        Assert.All(hosts.Taken, t => Assert.Equal(StatusMessageKind.Removed, t.Message.Kind));

        hosts.Status.Clear();
        Pass(1);
        await service.PublishAsync(CancellationToken.None);
        Assert.Equal("dead.example.net", hosts.Taken.Last().Host);
        Pass(1);
        await service.PublishAsync(CancellationToken.None);
        Assert.Equal(4, hosts.Taken.Count);
    }

    [Fact]
    public async Task A_status_host_that_is_left_with_an_older_key_first_gets_the_new_one_and_a_dead_one_is_given_up_after_a_month()
    {
        await PageAsync();
        Assert.True(await PublishAsync());
        byte[] first;
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            first = (await db.StatusSigningKeys.AsNoTracking().SingleAsync()).PublicKey;
        }

        await _fixture.Settings().SetAsync(SettingKeys.StatusHost, new StatusHostSettings(), false, null);
        await _fixture.Settings().SetStringAsync(SettingKeys.StatusKeyRenewalAskedAt, "now", false, null);
        await _fixture.Settings().SetStringAsync(SettingKeys.StatusHostLeft, "status.example.net", false, null);
        await LeftAsync("dead.example.net");
        var hosts = new LeftHosts();
        hosts.Keys["status.example.net"] = first;
        hosts.Status["dead.example.net"] = HttpStatusCode.BadGateway;
        var service = _fixture.StatusPublish(hosts);
        for (var i = 0; i < 3; i++)
        {
            Pass(1);
            await service.PublishAsync(CancellationToken.None);
        }

        Assert.Equal([StatusMessageKind.KeyChanged, StatusMessageKind.Removed], hosts.Taken.Select(t => t.Message.Kind));
        var asked = hosts.Waiting;
        Pass(60 * 24 * 31);
        await service.PublishAsync(CancellationToken.None);
        Assert.Equal(asked, hosts.Waiting);
        Assert.Equal("", await _fixture.Settings().GetStringAsync(SettingKeys.StatusHostLeftFor("dead.example.net")));
    }

    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && waiting.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(20);
        }

        return condition();
    }

    [Fact]
    public async Task An_update_is_announced_and_no_snapshot_ends_it_early()
    {
        var announcer = _fixture.UpdateAnnouncer(_host);
        Assert.Equal(Fleeto.Workers.StatusPages.UpdateAnnouncer.NothingToAnnounce, (await announcer.RunAsync("check", CancellationToken.None)).ExitCode);
        await PageAsync();
        Assert.Equal(0, (await announcer.RunAsync("start", CancellationToken.None)).ExitCode);
        Pass(1);
        Assert.False(await PublishAsync());
        Assert.Equal(0, (await announcer.RunAsync("end", CancellationToken.None)).ExitCode);
        Pass(1);
        Assert.True(await PublishAsync());
        Assert.Equal([StatusMessageKind.UpdateStarted, StatusMessageKind.UpdateEnded, StatusMessageKind.Snapshot], _host.Messages.Select(m => m.Kind));

        Pass(1);
        _host.Status = HttpStatusCode.BadGateway;
        Assert.Equal(1, (await announcer.RunAsync("start", CancellationToken.None)).ExitCode);
        _host.Status = HttpStatusCode.OK;
        Pass(1);
        Assert.True(await PublishAsync());
    }

    [Fact]
    public async Task The_answer_of_the_status_host_is_not_trusted()
    {
        var setup = await PageAsync();
        _host.Measurements =
        [
            Seen(setup, 1, true) with { TargetId = Guid.NewGuid() },
            Seen(setup, 2, true, _fixture.Now.AddDays(-30)),
            Seen(setup, 3, true, _fixture.Now.AddDays(1)),
            Seen(setup, 4, true) with { StatusCode = 999_999, ResponseMilliseconds = -5 }
        ];
        Assert.True(await PublishAsync());
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var period = Assert.Single(await db.StatusTargetPeriods.AsNoTracking().ToListAsync());
        Assert.Equal((setup.Target.Id, null, null), (period.StatusTargetId, period.StatusCode, period.ResponseMilliseconds));
    }

    [Fact]
    public async Task Measurements_close_together_make_no_periods_of_their_own()
    {
        var setup = await PageAsync();
        var start = _fixture.Now.AddMinutes(-5);
        // Up, down, down and again, a microsecond apart: every three would make two periods.
        _host.Measurements = [.. Enumerable.Range(0, 30).Select(i => Seen(setup, i + 1, i % 3 == 0, start.AddMicroseconds(i)))];
        Assert.True(await PublishAsync());
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(1, await db.StatusTargetPeriods.CountAsync(p => p.StatusTargetId == setup.Target.Id));
    }

    [Fact]
    public async Task A_status_host_that_keeps_changing_its_mind_is_not_followed_for_the_rest_of_the_day()
    {
        var setup = await PageAsync();
        var start = _fixture.Now.AddHours(-30);
        // A measurement a minute for 30 hours, in three answers: honest in pace, but two changes every three minutes.
        var all = Enumerable.Range(0, 1800).Select(i => Seen(setup, i + 1, i % 3 == 0, start.AddMinutes(i))).ToList();
        foreach (var part in all.Chunk(600))
        {
            _host.Measurements = [.. part];
            Assert.True(await PublishAsync());
            Pass(1);
        }

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        var periods = await db.StatusTargetPeriods.AsNoTracking().Where(p => p.StatusTargetId == setup.Target.Id).OrderBy(p => p.StartedAt).ToListAsync();
        Assert.All(periods, p => Assert.InRange(periods.Count(o => o.StartedAt > p.StartedAt.AddDays(-1) && o.StartedAt <= p.StartedAt), 1, 100));
        // Time after the limit is not measured from there; a day later it counts again.
        Assert.Contains(periods.Zip(periods.Skip(1)), pair => pair.Second.StartedAt - pair.First.LastMeasuredAt > TimeSpan.FromHours(12));
    }

    [Fact]
    public async Task When_the_line_of_the_instance_itself_is_gone_no_target_goes_down()
    {
        var setup = await PageAsync();
        await MeasureAsync(ProbeOutcome.Up);
        await PublishAsync();
        await UpdateAsync();
        for (var i = 0; i < 8; i++)
        {
            Pass(1);
            await MeasureAsync(i < 3 ? ProbeOutcome.Up : ProbeOutcome.Down);
            await UpdateAsync();
        }

        Assert.Null(await CurrentAsync(setup));
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.False(await db.StatusPeriods.AnyAsync(p => p.Status == ServiceStatus.Down));
    }

    [Fact]
    public async Task An_announcement_that_runs_out_of_time_is_taken_back()
    {
        await PageAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var (exitCode, _) = await _fixture.UpdateAnnouncer(new SilentHandler()).RunAsync("start", limit.Token);

        Assert.Equal(1, exitCode);
        Assert.True(string.IsNullOrEmpty(await _fixture.Settings().GetStringAsync(SettingKeys.StatusUpdateAnnouncedAt)));
        Pass(1);
        Assert.True(await PublishAsync());
    }

    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
