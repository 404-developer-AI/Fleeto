using System.Net;
using System.Text.Json;
using Fleeto.StatusPages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Xunit;

namespace Fleeto.StatusHost.Tests;

/// <summary>The status host as an instance and a visitor see it, with two linked instances and a clock of its own.</summary>
public sealed class StatusHostTests : IDisposable
{
    private const string Fqdn = "status.example.net";
    private const string ClientPath = "client-abcdefghijklmnopqrstuvwxyz";
    private readonly string _folder = Directory.CreateTempSubdirectory("status-host-tests-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 19, 13, 0, 0, TimeSpan.Zero));
    private readonly Linked _one;
    private readonly Linked _two;
    private WebApplicationFactory<Program> _host;

    private sealed record Linked(Guid Id, byte[] Key, string Domain);

    public StatusHostTests()
    {
        _one = Link("uptime.one.example");
        _two = Link("uptime.two.example");
        _host = Start();
    }

    public void Dispose()
    {
        _host.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private static (byte[] Private, string Public) NewKey()
    {
        var key = new Ed25519PrivateKeyParameters(new SecureRandom());
        return (key.GetEncoded(), Convert.ToBase64String(key.GeneratePublicKey().GetEncoded()));
    }

    private Linked Link(string domain)
    {
        var (key, publicKey) = NewKey();
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "instances")).FullName;
        File.WriteAllText(Path.Combine(folder, $"{id:N}.json"), JsonSerializer.Serialize(new { instanceId = id, publicKey, domains = new[] { domain } }));
        return new Linked(id, key, domain);
    }

    /// <param name="settings">Limits other than the usual ones, so a test reaches them with little data.</param>
    private WebApplicationFactory<Program> Start(params (string Name, string Value)[] settings) => new WebApplicationFactory<Program>().WithWebHostBuilder(web => settings
        .Aggregate(web, (builder, s) => builder.UseSetting("StatusHost:" + s.Name, s.Value))
        .UseSetting("StatusHost:Fqdn", Fqdn)
        .UseSetting("StatusHost:InstancesPath", Path.Combine(_folder, "instances"))
        .UseSetting("StatusHost:DataPath", Path.Combine(_folder, "data"))
        .ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(_time);
            // The loops are called by hand; nothing is measured over the network.
            foreach (var loop in services.Where(s => s.ServiceType == typeof(IHostedService)
                && (s.ImplementationType == typeof(RefreshLoop) || s.ImplementationType == typeof(MeasureLoop))).ToList())
            {
                services.Remove(loop);
            }
        }));

    private HostedInstance Hosted(Linked instance) => _host.Services.GetRequiredService<InstanceRegistry>().ById(instance.Id)!;

    private static PageEntry Page(string domain, string path = ClientPath, string title = "Services", ComponentStatus status = ComponentStatus.Working, Guid? id = null)
    {
        var (content, hash) = StatusProtocol.Pack(new PageContent
        {
            Language = PageLanguage.English,
            TimeZone = "Europe/Brussels",
            Title = title,
            Look = new PageLook { Name = "Example", Accent = "#0F766E", Logo = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) },
            Components = [new PageComponent { Id = Guid.NewGuid(), Name = "Mail server", Status = status, Days = [] }]
        });
        return new PageEntry { Id = id ?? Guid.NewGuid(), Host = domain, Path = path, Hash = hash, Content = content };
    }

    private StatusMessage Message(Linked instance, StatusMessageKind kind, params PageEntry[] pages) =>
        new() { Format = 1, InstanceId = instance.Id, SentAt = Now, Kind = kind, Pages = pages };

    private async Task<(HttpStatusCode Status, StatusAnswer? Answer)> SendAsync(Linked instance, StatusMessage message, byte[]? key = null, string host = Fqdn)
    {
        var body = StatusProtocol.Serialize(message);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{host}{StatusProtocol.MessagePath}") { Content = new ByteArrayContent(body) };
        request.Headers.Add(StatusProtocol.InstanceHeader, instance.Id.ToString());
        request.Headers.Add(StatusProtocol.SignatureHeader, Convert.ToBase64String(StatusProtocol.Sign(key ?? instance.Key, body)));
        using var response = await _host.CreateClient().SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return (response.StatusCode, response.IsSuccessStatusCode ? StatusProtocol.Deserialize<StatusAnswer>(bytes) : null);
    }

    private Task<HttpResponseMessage> GetAsync(string domain, string path) => _host.CreateClient().GetAsync($"http://{domain}/{path}");

    private async Task<string> HtmlAsync(string domain, string path = ClientPath) => await (await GetAsync(domain, path)).Content.ReadAsStringAsync();

    private void Pass(double minutes)
    {
        _time.Advance(TimeSpan.FromMinutes(minutes));
        Hosted(_one).Tick();
    }

    [Fact]
    public async Task A_page_is_shown_under_its_own_domain_only_and_every_other_address_gets_the_same_404()
    {
        var (status, answer) = await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, Page(_one.Domain)));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([1], answer!.Formats);

        using var page = await GetAsync(_one.Domain, ClientPath);
        Assert.Contains("All services are working", await page.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("unsafe", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("noindex", page.Headers.GetValues("X-Robots-Tag").Single());
        Assert.False(page.Headers.Contains("Set-Cookie"));
        Assert.Equal("image/png", (await GetAsync(_one.Domain, ClientPath + "/logo")).Content.Headers.ContentType!.MediaType);

        foreach (var (domain, path) in new[] { (_two.Domain, ClientPath), (_one.Domain, ""), (_one.Domain, "client-" + new string('a', 26)), (Fqdn, ClientPath), (Fqdn, "health") })
        {
            using var other = await GetAsync(domain, path);
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
            Assert.Empty(await other.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task Only_the_instance_itself_writes_its_pages_and_only_under_its_own_domain()
    {
        var foreign = Message(_one, StatusMessageKind.Snapshot, Page(_one.Domain));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(_one, foreign, _two.Key)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot, Page(_one.Domain)))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(_two, foreign, _two.Key)).Status);
        var unknown = new Linked(Guid.NewGuid(), _one.Key, _one.Domain);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(unknown, Message(unknown, StatusMessageKind.Snapshot))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_one, foreign, host: _one.Domain)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_one.Domain, ClientPath)).StatusCode);
    }

    [Theory]
    [InlineData(StatusMessageKind.Snapshot)]
    [InlineData(StatusMessageKind.Withdrawn)]
    [InlineData(StatusMessageKind.Removed)]
    [InlineData(StatusMessageKind.KeyChanged)]
    [InlineData(StatusMessageKind.UpdateStarted)]
    [InlineData(StatusMessageKind.UpdateEnded)]
    public async Task A_message_that_was_meant_for_another_status_host_changes_nothing(StatusMessageKind kind)
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, Page(_one.Domain)) with { Recipient = Fqdn })).Status);
        Pass(1);
        var elsewhere = Message(_one, kind) with { Recipient = "status.other.example", NextPublicKey = NewKey().Public };
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(_one, elsewhere)).Status);
        Assert.Contains("Mail server", await HtmlAsync(_one.Domain));

        // Refused, so it does not count as the last message, and the key is still the same. An older Fleeto names nobody.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot))).Status);
    }

    [Fact]
    public async Task A_replay_is_refused_also_after_a_restart_and_the_page_is_still_there()
    {
        var message = Message(_one, StatusMessageKind.Snapshot, Page(_one.Domain));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, message)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(_one, message)).Status);

        _host.Dispose();
        _host = Start();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(_one, message)).Status);
        Assert.Contains("Mail server", await HtmlAsync(_one.Domain));
    }

    [Fact]
    public async Task Content_travels_only_when_it_changed_and_a_page_that_is_not_listed_disappears()
    {
        var page = Page(_one.Domain);
        Assert.Equal([page.Id], (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, page with { Content = null }))).Answer!.MissingPages);
        Pass(1);
        Assert.Empty((await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, page))).Answer!.MissingPages);
        Pass(1);
        var renewed = page with { Content = null, Path = "client-" + new string('b', 26) };
        Assert.Empty((await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, renewed))).Answer!.MissingPages);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_one.Domain, ClientPath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(_one.Domain, renewed.Path)).StatusCode);
        Pass(1);
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot));
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_one.Domain, renewed.Path)).StatusCode);
    }

    [Fact]
    public async Task A_withdrawal_only_takes_away_and_the_pages_that_stay_remain_interrupted()
    {
        static string PathOf(string letter) => "client-" + string.Concat(Enumerable.Repeat(letter, 26));
        var gone = Page(_one.Domain);
        var renewed = Page(_one.Domain, PathOf("b"));
        var stays = Page(_one.Domain, PathOf("c"));
        var target = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.example.be" };
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, gone, renewed, stays) with { Targets = [target] });
        Pass(10);

        var moved = renewed with { Content = null, Path = PathOf("d") };
        var added = Page(_one.Domain, PathOf("e"));
        var other = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "mail.example.be" };
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(_one, Message(_one, StatusMessageKind.Withdrawn, added))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.Withdrawn, moved, stays with { Content = null },
            added with { Content = null }) with { Targets = [target, other] })).Status);

        foreach (var path in new[] { gone.Path, renewed.Path, added.Path })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_one.Domain, path)).StatusCode);
        }

        Assert.Contains("temporarily interrupted", await HtmlAsync(_one.Domain, moved.Path));
        Assert.Contains("temporarily interrupted", await HtmlAsync(_one.Domain, stays.Path));
        Assert.Equal([target.Id], Hosted(_one).Targets.Select(t => t.Id));
    }

    [Fact]
    public async Task Without_snapshots_a_page_never_stays_green()
    {
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, Page(_one.Domain)));
        Pass(2);
        Assert.Contains("All services are working", await HtmlAsync(_one.Domain));
        Pass(2);
        var html = await HtmlAsync(_one.Domain);
        Assert.Contains("temporarily interrupted", html);
        Assert.Contains("Last checked at 14:00", html);
        Assert.DoesNotContain("All services are working", html);
    }

    [Fact]
    public async Task An_announced_update_keeps_the_last_status_until_it_ends_or_takes_too_long()
    {
        var page = Page(_one.Domain);
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, page));
        Pass(1);
        await SendAsync(_one, Message(_one, StatusMessageKind.UpdateStarted));
        Pass(30);
        Assert.Contains("is being updated", await HtmlAsync(_one.Domain));
        await SendAsync(_one, Message(_one, StatusMessageKind.UpdateEnded));
        Pass(1);
        Assert.Contains("is being updated", await HtmlAsync(_one.Domain));
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, page));
        Assert.Contains("All services are working", await HtmlAsync(_one.Domain));

        Pass(1);
        await SendAsync(_one, Message(_one, StatusMessageKind.UpdateStarted));
        Pass(121);
        Assert.Contains("temporarily interrupted", await HtmlAsync(_one.Domain));
    }

    [Fact]
    public async Task A_key_is_replaced_by_a_message_of_the_old_key_and_by_linking_again()
    {
        var (next, nextPublic) = NewKey();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.KeyChanged) with { NextPublicKey = nextPublic })).Status);
        Pass(1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot), next)).Status);

        // Linked again with a new key after a leak: the announced key no longer counts.
        var (fresh, freshPublic) = NewKey();
        File.WriteAllText(Path.Combine(_folder, "instances", $"{_one.Id:N}.json"),
            JsonSerializer.Serialize(new { instanceId = _one.Id, publicKey = freshPublic, domains = new[] { _one.Domain } }));
        _host.Dispose();
        _host = Start();
        Pass(1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot), next)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot), fresh)).Status);
    }

    [Fact]
    public async Task Measurements_are_kept_until_the_instance_has_stored_them_also_over_a_restart()
    {
        var target = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Http, Address = "https://www.example.be/" };
        var snapshot = Message(_one, StatusMessageKind.Snapshot) with { Targets = [target] };
        await SendAsync(_one, snapshot);
        Hosted(_one).Add([(target.Id, Now, new ProbeResult(ProbeOutcome.Up, 200, 12)), (Guid.NewGuid(), Now, new ProbeResult(ProbeOutcome.Up)),
            (target.Id, Now, new ProbeResult(ProbeOutcome.Refused))]);

        _host.Dispose();
        _host = Start();
        Pass(1);
        var first = Assert.Single((await SendAsync(_one, snapshot with { SentAt = Now })).Answer!.Measurements);
        Assert.Equal((target.Id, true, 200), (first.TargetId, first.Up, first.StatusCode));
        Pass(1);
        // The answer got lost: the same measurement comes again.
        Assert.Equal(first.Id, Assert.Single((await SendAsync(_one, snapshot with { SentAt = Now })).Answer!.Measurements).Id);
        Pass(1);
        Assert.Empty((await SendAsync(_one, snapshot with { SentAt = Now, StoredMeasurement = first.Id })).Answer!.Measurements);
    }

    [Fact]
    public async Task A_measurement_after_a_restart_is_never_taken_for_a_stored_one()
    {
        var target = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.example.be" };
        var snapshot = Message(_one, StatusMessageKind.Snapshot) with { Targets = [target] };
        await SendAsync(_one, snapshot);
        Hosted(_one).Add([(target.Id, Now, new ProbeResult(ProbeOutcome.Up)), (target.Id, Now, new ProbeResult(ProbeOutcome.Up))]);
        Pass(1);
        var stored = (await SendAsync(_one, snapshot with { SentAt = Now })).Answer!.Measurements.Max(m => m.Id);
        Pass(1);
        await SendAsync(_one, snapshot with { SentAt = Now, StoredMeasurement = stored });

        _host.Dispose();
        _host = Start();
        Hosted(_one).Add([(target.Id, Now, new ProbeResult(ProbeOutcome.Down))]);
        Pass(1);
        Assert.False(Assert.Single((await SendAsync(_one, snapshot with { SentAt = Now, StoredMeasurement = stored })).Answer!.Measurements).Up);
    }

    [Fact]
    public async Task Waiting_measurements_stay_few_and_every_change_is_kept()
    {
        var target = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.example.be" };
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot) with { Targets = [target] });
        for (var minute = 0; minute < 120; minute++)
        {
            Hosted(_one).Add([(target.Id, Now, new ProbeResult(minute is 60 ? ProbeOutcome.Down : ProbeOutcome.Up))]);
            Pass(1);
        }

        var kept = (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot) with { Targets = [target] })).Answer!.Measurements;
        Assert.InRange(kept.Count, 20, 45);
        var down = kept.ToList().FindIndex(m => !m.Up);
        Assert.Equal(TimeSpan.FromMinutes(1), kept[down + 1].MeasuredAt - kept[down].MeasuredAt);
    }

    [Fact]
    public async Task An_instance_that_is_gone_for_30_days_or_removes_itself_leaves_nothing_behind()
    {
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, Page(_one.Domain)));
        Pass(60 * 24 * 31);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_one.Domain, ClientPath)).StatusCode);

        await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot, Page(_two.Domain)));
        _time.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(_two, Message(_two, StatusMessageKind.Removed));
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_two.Domain, ClientPath)).StatusCode);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_folder, "data"), "state.json", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("Mail server", await File.ReadAllTextAsync(file));
        }
    }

    [Fact]
    public async Task A_status_host_without_an_internet_line_does_not_report_everything_down()
    {
        var loop = new MeasureLoop(_host.Services.GetRequiredService<InstanceRegistry>(), new TargetProbe(_ => false, "test"), _time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MeasureLoop>.Instance);
        var one = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.one.example" };
        var two = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.two.example" };
        async Task RoundAsync(params Guid[] up)
        {
            foreach (var instance in new[] { _two, _one })
            {
                await loop.RoundAsync(Hosted(instance),
                    (target, _) => Task.FromResult(new ProbeResult(up.Contains(target.Id) ? ProbeOutcome.Up : ProbeOutcome.Down)), CancellationToken.None);
            }
        }

        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot) with { Targets = [one] });
        await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot) with { Targets = [two] });

        // Heard a moment ago, so the line works: down is down.
        await RoundAsync();
        // Nothing answers and nobody was heard: dropped.
        Pass(5);
        await RoundAsync();
        // The instances are away, but a target of one of them answers: the line works, also for the other.
        Pass(5);
        await RoundAsync(two.Id);
        // One instance is heard again: the line works.
        Pass(5);
        var answer = (await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot) with { Targets = [two] })).Answer!;
        Assert.Equal([false, true], answer.Measurements.Select(m => m.Up));
        await RoundAsync();

        var kept = (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot) with { Targets = [one] })).Answer!.Measurements;
        Assert.Equal([0, 10, 15], kept.Select(m => (int)(m.MeasuredAt - kept[0].MeasuredAt).TotalMinutes));
        Assert.All(kept, m => Assert.False(m.Up));
    }

    /// <summary>A body whose first bytes arrive and whose rest never does.</summary>
    private sealed class UnfinishedContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(new byte[1024], cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private Task<HttpResponseMessage> SendUnsignedAsync(Linked instance, HttpContent content, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://{Fqdn}{StatusProtocol.MessagePath}") { Content = content };
        request.Headers.Add(StatusProtocol.InstanceHeader, instance.Id.ToString());
        request.Headers.Add(StatusProtocol.SignatureHeader, Convert.ToBase64String(new byte[64]));
        // Not CreateClient of the factory: its handler reads the whole body before it sends anything.
        return _host.Server.CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    [Fact]
    public async Task An_unsigned_body_that_never_ends_is_the_only_one_of_its_sender_and_ends_by_itself()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var held = SendUnsignedAsync(_one, new UnfinishedContent(), stop.Token);

        // The held request arrives in its own time; from then on the next one is refused before its body is read.
        var second = HttpStatusCode.Unauthorized;
        for (var attempt = 0; attempt < 30 && second == HttpStatusCode.Unauthorized; attempt++)
        {
            await Task.Delay(50, stop.Token);
            using var response = await SendUnsignedAsync(_one, new ByteArrayContent(new byte[16]), stop.Token);
            second = response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.ServiceUnavailable, second);
        Assert.False(held.IsCompleted);
        // Another instance does not notice.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot))).Status);

        _time.Advance(TimeSpan.FromSeconds(61));
        using var ended = await held;
        Assert.Equal(HttpStatusCode.RequestTimeout, ended.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot))).Status);
    }

    [Fact]
    public void Messages_held_at_the_same_time_are_limited_over_all_instances()
    {
        var slots = new MessageSlots();
        var instances = Enumerable.Range(0, MessageSlots.Known + 1).Select(_ => Guid.NewGuid()).ToList();

        // Whoever knows one id holds one place, from however many networks; the other instances get in.
        var first = slots.TryTake(instances[0], "stranger-1");
        Assert.NotNull(first);
        Assert.Null(slots.TryTake(instances[0], "stranger-2"));
        var second = slots.TryTake(instances[1], "own-1");
        Assert.NotNull(second);
        Assert.Null(slots.TryTake(instances[2], "own-2"));

        first.Dispose();
        first.Dispose();
        Assert.NotNull(slots.TryTake(instances[2], "stranger-3"));
        Assert.Null(slots.TryTake(instances[0], "stranger-1"));

        // With those places gone, the instances that sent before still get in from their own network, up to the limit.
        for (var i = 0; i < instances.Count; i++)
        {
            slots.Accepted(instances[i], $"own-{i}");
        }

        for (var i = 0; i < MessageSlots.Known; i++)
        {
            Assert.NotNull(slots.TryTake(instances[i], $"own-{i}"));
        }

        Assert.Null(slots.TryTake(instances[0], "own-0"));
        Assert.Null(slots.TryTake(instances[^1], $"own-{MessageSlots.Known}"));
    }

    [Fact]
    public async Task A_target_whose_measurement_fails_unexpectedly_costs_no_other_target_its_measurement()
    {
        var loop = new MeasureLoop(_host.Services.GetRequiredService<InstanceRegistry>(), new TargetProbe(_ => false, "test"), _time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MeasureLoop>.Instance);
        var broken = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.one.example" };
        var beside = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "mail.one.example" };
        var other = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.two.example" };
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot) with { Targets = [broken, beside] });
        await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot) with { Targets = [other] });

        foreach (var instance in new[] { _one, _two })
        {
            await loop.RoundAsync(Hosted(instance),
                (target, _) => target.Id == broken.Id ? throw new UriFormatException() : Task.FromResult(new ProbeResult(ProbeOutcome.Up)), CancellationToken.None);
        }

        Pass(1);
        var one = (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot) with { Targets = [broken, beside] })).Answer!.Measurements;
        var two = (await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot) with { Targets = [other] })).Answer!.Measurements;
        // Nothing is said about the target itself: a fault of the status host is not an outage.
        Assert.Equal(beside.Id, Assert.Single(one).TargetId);
        Assert.Equal(other.Id, Assert.Single(two).TargetId);
    }

    private sealed class LogLines : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = [];

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task The_address_a_visitor_asks_for_reaches_no_log()
    {
        var log = new LogLines();
        await using var host = _host.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(log)));
        for (var i = 0; i < 305; i++)
        {
            // The last ones are above the limit per address, which is judged after the framework logs the start of a request.
            using var response = await host.CreateClient().GetAsync($"http://{_one.Domain}/{ClientPath}?secret-query");
            Assert.Equal(i < 300 ? HttpStatusCode.NotFound : HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        // Control: the log is listened to.
        host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Test").Log(
            Microsoft.Extensions.Logging.LogLevel.Information, 0, "control", null, (state, _) => state);
        Assert.Contains("control", log.Lines);
        Assert.Empty(log.Lines.Where(l => l.Contains(ClientPath, StringComparison.Ordinal) || l.Contains("secret-query", StringComparison.Ordinal)).Take(3));
    }

    private static string PathOf(int number) => "client-" + new string((char)('a' + number), 26);

    private void Restart(params (string Name, string Value)[] settings)
    {
        _host.Dispose();
        _host = Start(settings);
    }

    [Fact]
    public async Task One_instance_cannot_take_more_room_than_its_share_also_with_small_messages()
    {
        // Room for a few pages: 200 KB over two instances.
        Restart(("PageRoom", "200000"));
        var pages = new List<PageEntry>();
        var refused = false;
        for (var i = 0; i < 20 && !refused; i++)
        {
            Pass(1);
            var next = Page(_one.Domain, PathOf(i));
            var (status, _) = await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, [.. pages.Select(p => p with { Content = null }), next]));
            refused = status == HttpStatusCode.RequestEntityTooLarge;
            if (!refused)
            {
                Assert.Equal(HttpStatusCode.OK, status);
                pages.Add(next);
            }
        }

        Assert.True(refused);
        Assert.NotEmpty(pages);
        // What was accepted stays, and the other instance has its own share.
        Assert.Contains("Mail server", await HtmlAsync(_one.Domain, pages[^1].Path));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot, Page(_two.Domain)))).Status);
        // The refused message does not count, so a smaller one of the same moment is accepted.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, pages[0]))).Status);
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("too much")]
    public async Task An_instance_whose_data_cannot_be_used_starts_without_it_and_the_others_stay(string how)
    {
        var page = Page(_one.Domain);
        var last = Message(_one, StatusMessageKind.Snapshot, page);
        await SendAsync(_one, last);
        await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot, Page(_two.Domain)));
        _host.Dispose();
        var state = Path.Combine(_folder, "data", _one.Id.ToString("N"), "state.json");
        if (how == "broken")
        {
            await File.WriteAllTextAsync(state, "{\"pages\":[{");
            _host = Start();
        }
        else
        {
            await File.AppendAllTextAsync(state, new string(' ', 3_000_000));
            _host = Start(("PageRoom", "200000"));
        }

        Assert.Contains("Mail server", await HtmlAsync(_two.Domain));
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_one.Domain, ClientPath)).StatusCode);
        // Nobody knows the time of the last message any more, so nothing from before the start is accepted.
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(_one, last)).Status);
        Pass(1);
        Assert.Equal([page.Id], (await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, page with { Content = null }))).Answer!.MissingPages);
        Pass(1);
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot, page));
        Assert.Contains("Mail server", await HtmlAsync(_one.Domain));
    }

    [Fact]
    public async Task Measurements_nobody_collects_have_a_maximum_and_the_newest_stay_also_over_a_restart()
    {
        Restart(("MeasurementRoom", "200"));
        var target = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.example.be" };
        var snapshot = Message(_one, StatusMessageKind.Snapshot) with { Targets = [target] };
        await SendAsync(_one, snapshot);
        for (var minute = 0; minute < 300; minute++)
        {
            Pass(1);
            Hosted(_one).Add([(target.Id, Now, new ProbeResult(minute % 2 == 0 ? ProbeOutcome.Up : ProbeOutcome.Down))]);
        }

        var newest = Now;
        var file = Path.Combine(_folder, "data", _one.Id.ToString("N"), "measurements.jsonl");
        Assert.InRange((await File.ReadAllLinesAsync(file)).Length, 50, 100);
        Restart(("MeasurementRoom", "100"));
        Pass(1);
        var kept = (await SendAsync(_one, snapshot with { SentAt = Now })).Answer!.Measurements;
        Assert.InRange(kept.Count, 25, 50);
        Assert.Equal(newest, kept[^1].MeasuredAt);
    }

    [Fact]
    public async Task The_access_log_stops_at_its_size_for_the_day_and_old_files_leave_before_anything_is_written()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "log", "access")).FullName;
        var old = Path.Combine(folder, $"{Now.AddDays(-8):yyyy-MM-dd}.log");
        await File.WriteAllTextAsync(old, "old");
        var today = Path.Combine(folder, $"{Now:yyyy-MM-dd}.log");
        // The file of today cannot be written, as on a full disk.
        Directory.CreateDirectory(today);
        using (var log = new AccessLog(new StatusHostOptions { DataPath = Path.Combine(_folder, "log") }, _time))
        {
            await log.StartAsync(CancellationToken.None);
            log.Write(IPAddress.Parse("198.51.100.7"), null, 404);
            Assert.True(await UntilAsync(() => !File.Exists(old)));
            Assert.False(log.ExecuteTask!.IsCompleted);
            await log.StopAsync(CancellationToken.None);
        }

        Directory.Delete(today);
        var host = _host.WithWebHostBuilder(web => web.UseSetting("StatusHost:DataPath", Path.Combine(_folder, "log")).UseSetting("StatusHost:AccessLogBytesPerDay", "20000"));
        await using (host)
        {
            var log = host.Services.GetRequiredService<AccessLog>();
            for (var i = 0; i < 6000; i++)
            {
                log.Write(IPAddress.Parse("2001:db8::1"), null, 404);
            }

            Assert.True(await UntilAsync(() => File.Exists(today) && new FileInfo(today).Length > 19_000));
            _time.Advance(TimeSpan.FromDays(1));
            log.Write(IPAddress.Parse("2001:db8::2"), null, 404);
            Assert.True(await UntilAsync(() => File.Exists(Path.Combine(folder, $"{Now:yyyy-MM-dd}.log"))));
        }

        Assert.InRange(new FileInfo(today).Length, 1000, 20_200);
        Assert.Single(await File.ReadAllLinesAsync(today), l => l.Contains("full", StringComparison.Ordinal));
    }

    /// <summary>Without keeping the status host from writing at the same moment.</summary>
    private static int LinesOf(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd().Count(c => c == '\n');
    }

    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            try
            {
                if (condition())
                {
                    return true;
                }
            }
            catch (IOException)
            {
                // Being written at this moment.
            }

            await Task.Delay(20);
        }

        return false;
    }

    [Fact]
    public async Task Targets_of_one_instance_that_do_not_answer_hold_back_no_other_instance()
    {
        var loop = new MeasureLoop(_host.Services.GetRequiredService<InstanceRegistry>(), new TargetProbe(_ => false, "test"), _time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MeasureLoop>.Instance);
        var silent = Enumerable.Range(0, 200).Select(i => new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = $"w{i}.one.example" }).ToList();
        var quick = new MeasuringTarget { Id = Guid.NewGuid(), Kind = TargetKind.Ping, Address = "www.two.example" };
        await SendAsync(_one, Message(_one, StatusMessageKind.Snapshot) with { Targets = silent });
        await SendAsync(_two, Message(_two, StatusMessageKind.Snapshot) with { Targets = [quick] });

        using var stop = new CancellationTokenSource();
        var running = loop.RunAsync(async (target, token) =>
        {
            if (target.Id != quick.Id)
            {
                await Task.Delay(Timeout.Infinite, token);
            }

            return new ProbeResult(ProbeOutcome.Up);
        }, stop.Token);
        var file = Path.Combine(_folder, "data", _two.Id.ToString("N"), "measurements.jsonl");
        Assert.True(await UntilAsync(() => File.Exists(file) && LinesOf(file) == 1));
        // The next round of the quick one does not wait either.
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await UntilAsync(() => LinesOf(file) == 2));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public void The_status_host_never_measures_itself_or_a_private_address()
    {
        var allowed = MeasureLoop.Allowed(["20.1.2.3"]);
        Assert.True(allowed(IPAddress.Parse("20.1.2.4")));
        Assert.False(allowed(IPAddress.Parse("20.1.2.3")));
        Assert.False(allowed(IPAddress.Parse("::ffff:20.1.2.3")));
        Assert.False(allowed(IPAddress.Parse("10.0.0.1")));
        Assert.False(allowed(IPAddress.Parse("169.254.169.254")));
    }
}
