using System.Net;
using System.Text;
using Fleeto.Core.Domain;
using Fleeto.Infrastructure.Settings;
using Fleeto.Workers.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// The blocklists in the workers (0.7.0, security monitor step 3): a list that is on is fetched and replaces its entries in one go,
/// a broken or failing fetch keeps the previous list and says why, CrowdSec is asked with Basic Auth at its own address only, and
/// a list switched off is emptied.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class IpFeedServiceTests
{
    private readonly WorkersFixture _fixture;

    public IpFeedServiceTests(WorkersFixture fixture) => _fixture = fixture;

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Dictionary<string, (HttpStatusCode Status, string Body)> Responses { get; } = new(StringComparer.Ordinal);
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var (status, body) = Responses.GetValueOrDefault(request.RequestUri!.ToString(), (HttpStatusCode.NotFound, ""));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") });
        }
    }

    private IpFeedService Service(FakeHandler handler) =>
        new(_fixture.Db.DbFactory, _fixture.Db.DataSource, _fixture.Settings(), _fixture.Db.Bus, _fixture.Heartbeat(), _fixture.Db.Time,
            NullLogger<IpFeedService>.Instance, handler);

    private async Task ResetAsync(params string[] enabled)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.IpFeedEntries.ExecuteDeleteAsync();
        await db.IpFeeds.ExecuteUpdateAsync(s => s.SetProperty(f => f.Enabled, f => enabled.Contains(f.Key)).SetProperty(f => f.EntryCount, 0)
            .SetProperty(f => f.LastAttemptAt, (DateTime?)null).SetProperty(f => f.LastSuccessAt, (DateTime?)null)
            .SetProperty(f => f.Problem, (string?)null).SetProperty(f => f.RefreshRequestedAt, (DateTime?)null));
        await db.Settings.Where(s => s.Key == SettingKeys.CrowdSecFeed).ExecuteDeleteAsync();
    }

    private static string Lines(int count, int third = 69) =>
        string.Join('\n', Enumerable.Range(0, count).Select(i => $"81.{2 + i / 250}.{third}.{i % 250}"));

    [Fact]
    public async Task A_list_is_fetched_replaced_in_one_go_and_kept_when_the_next_one_looks_broken()
    {
        await ResetAsync(IpFeeds.FeodoTracker);
        var url = IpFeeds.Find(IpFeeds.FeodoTracker)!.Urls[0];
        var handler = new FakeHandler();
        handler.Responses[url] = (HttpStatusCode.OK, "# header\n" + Lines(200) + "\n10.0.0.1\n");
        var service = Service(handler);

        Assert.Equal([IpFeeds.FeodoTracker], await service.RefreshDueAsync(CancellationToken.None));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var feed = await db.IpFeeds.SingleAsync(f => f.Key == IpFeeds.FeodoTracker);
            Assert.Equal((200, (string?)null), (feed.EntryCount, feed.Problem));
            Assert.Equal(200, await db.IpFeedEntries.CountAsync(e => e.Feed == IpFeeds.FeodoTracker));
            Assert.Contains("Fleeto/", handler.Requests[0].Headers.UserAgent.ToString());
        }

        // Not due again for six hours.
        Assert.Empty(await service.RefreshDueAsync(CancellationToken.None));

        // Six hours later the source sends half a list: refused, the 200 stay.
        _fixture.Db.Time.Advance(IpFeeds.RefreshInterval);
        handler.Responses[url] = (HttpStatusCode.OK, Lines(50));
        await service.RefreshDueAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var feed = await db.IpFeeds.SingleAsync(f => f.Key == IpFeeds.FeodoTracker);
            Assert.Contains("shrank", feed.Problem);
            Assert.Equal(200, await db.IpFeedEntries.CountAsync(e => e.Feed == IpFeeds.FeodoTracker));
        }

        // An admin switches it off: emptied.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.IpFeeds.Where(f => f.Key == IpFeeds.FeodoTracker).ExecuteUpdateAsync(s => s.SetProperty(f => f.Enabled, false));
        }

        await service.RefreshDueAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Equal(0, await db.IpFeedEntries.CountAsync(e => e.Feed == IpFeeds.FeodoTracker));
        }
    }

    [Fact]
    public async Task CrowdSec_is_asked_with_basic_auth_at_its_own_address_and_a_refused_login_is_explained()
    {
        await ResetAsync(IpFeeds.CrowdSec);
        var handler = new FakeHandler();
        var service = Service(handler);
        await service.RefreshDueAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Contains("No CrowdSec integration", (await db.IpFeeds.SingleAsync(f => f.Key == IpFeeds.CrowdSec)).Problem);
        }

        Assert.Empty(handler.Requests);
        await _fixture.Settings().SetAsync(SettingKeys.CrowdSecFeed, new CrowdSecFeedSettings("abc-123", "fleeto", "s3cret"), encrypted: true, userId: null);
        var url = "https://admin.api.crowdsec.net/v1/integrations/abc-123/content";
        handler.Responses[url] = (HttpStatusCode.Unauthorized, "");
        _fixture.Db.Time.Advance(IpFeeds.CrowdSecInterval);
        await service.RefreshDueAsync(CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(url, request.RequestUri!.ToString());
        Assert.Equal(("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("fleeto:s3cret"))), (request.Headers.Authorization!.Scheme, request.Headers.Authorization.Parameter));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Contains("refused the credentials", (await db.IpFeeds.SingleAsync(f => f.Key == IpFeeds.CrowdSec)).Problem);
        }

        handler.Responses[url] = (HttpStatusCode.OK, Lines(30, third: 70));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.IpFeeds.Where(f => f.Key == IpFeeds.CrowdSec).ExecuteUpdateAsync(s => s.SetProperty(f => f.RefreshRequestedAt, _fixture.Now));
        }

        await service.RefreshDueAsync(CancellationToken.None);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var feed = await db.IpFeeds.SingleAsync(f => f.Key == IpFeeds.CrowdSec);
            Assert.Equal((30, (string?)null, (DateTime?)null), (feed.EntryCount, feed.Problem, feed.RefreshRequestedAt));
        }
    }

    [Fact]
    public async Task CrowdSec_is_fetched_once_a_day_and_a_429_waits_a_day_too()
    {
        // The community plan of CrowdSec allows one pull of an integration a day and answers 429 to every pull before that.
        await ResetAsync(IpFeeds.CrowdSec);
        await _fixture.Settings().SetAsync(SettingKeys.CrowdSecFeed, new CrowdSecFeedSettings("abc-123", "fleeto", "s3cret"), encrypted: true, userId: null);
        var url = "https://admin.api.crowdsec.net/v1/integrations/abc-123/content";
        var handler = new FakeHandler();
        handler.Responses[url] = (HttpStatusCode.OK, Lines(30));
        var service = Service(handler);

        Assert.Equal([IpFeeds.CrowdSec], await service.RefreshDueAsync(CancellationToken.None));

        // Not after 6 hours, as the other lists, but after a day.
        _fixture.Db.Time.Advance(IpFeeds.RefreshInterval);
        Assert.Empty(await service.RefreshDueAsync(CancellationToken.None));
        _fixture.Db.Time.Advance(IpFeeds.CrowdSecInterval - IpFeeds.RefreshInterval);
        handler.Responses[url] = (HttpStatusCode.TooManyRequests, "");
        Assert.Equal([IpFeeds.CrowdSec], await service.RefreshDueAsync(CancellationToken.None));
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var feed = await db.IpFeeds.SingleAsync(f => f.Key == IpFeeds.CrowdSec);
            Assert.Contains("one pull of an integration a day", feed.Problem);
            Assert.Equal(30, feed.EntryCount);
        }

        // A refused pull is not tried again an hour later, only a day later.
        _fixture.Db.Time.Advance(IpFeeds.RetryInterval);
        Assert.Empty(await service.RefreshDueAsync(CancellationToken.None));
        _fixture.Db.Time.Advance(IpFeeds.CrowdSecInterval - IpFeeds.RetryInterval);
        handler.Responses[url] = (HttpStatusCode.OK, Lines(30));
        Assert.Equal([IpFeeds.CrowdSec], await service.RefreshDueAsync(CancellationToken.None));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task A_list_that_cannot_be_handled_never_holds_up_the_others_and_waits_for_its_next_attempt()
    {
        await ResetAsync(IpFeeds.FeodoTracker, IpFeeds.FireHolLevel1);
        var handler = new FakeHandler();
        handler.Responses[IpFeeds.Find(IpFeeds.FireHolLevel1)!.Urls[0]] = (HttpStatusCode.OK, Lines(60));
        var service = new IpFeedService(_fixture.Db.DbFactory, _fixture.Db.DataSource, _fixture.Settings(), _fixture.Db.Bus, _fixture.Heartbeat(),
            _fixture.Db.Time, NullLogger<IpFeedService>.Instance, new FailingFor(IpFeeds.Find(IpFeeds.FeodoTracker)!.Urls[0], handler));

        await service.RefreshDueAsync(CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var failed = await db.IpFeeds.AsNoTracking().SingleAsync(f => f.Key == IpFeeds.FeodoTracker);
            Assert.Contains("could not handle the list", failed.Problem);
            Assert.NotNull(failed.LastAttemptAt);
            Assert.Equal(60, (await db.IpFeeds.AsNoTracking().SingleAsync(f => f.Key == IpFeeds.FireHolLevel1)).EntryCount);
        }

        Assert.Empty(await service.RefreshDueAsync(CancellationToken.None));
        await ResetAsync();
    }

    [Fact]
    public async Task A_last_attempt_in_the_future_does_not_stop_a_list_and_one_that_covers_too_much_is_refused()
    {
        await ResetAsync(IpFeeds.FeodoTracker);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.IpFeeds.ExecuteUpdateAsync(s => s.SetProperty(f => f.LastAttemptAt, _fixture.Now.AddDays(400)));
        }

        var handler = new FakeHandler();
        handler.Responses[IpFeeds.Find(IpFeeds.FeodoTracker)!.Urls[0]] =
            (HttpStatusCode.OK, string.Join('\n', Enumerable.Range(40, 60).Select(i => $"{i}.0.0.0/8")));

        Assert.Equal([IpFeeds.FeodoTracker], await Service(handler).RefreshDueAsync(CancellationToken.None));

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Contains("of all IPv4 addresses", (await db.IpFeeds.AsNoTracking().SingleAsync(f => f.Key == IpFeeds.FeodoTracker)).Problem);
            Assert.False(await db.IpFeedEntries.AnyAsync());
        }

        await ResetAsync();
    }

    [Fact]
    public async Task A_list_that_is_too_large_is_refused_and_says_so()
    {
        await ResetAsync(IpFeeds.FeodoTracker);
        var handler = new FakeHandler();
        handler.Responses[IpFeeds.Find(IpFeeds.FeodoTracker)!.Urls[0]] = (HttpStatusCode.OK, "81.2.69.1\n#" + new string('x', IpFeeds.MaxDownloadBytes));

        await Service(handler).RefreshDueAsync(CancellationToken.None);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            Assert.Contains("larger than 16 MB", (await db.IpFeeds.AsNoTracking().SingleAsync(f => f.Key == IpFeeds.FeodoTracker)).Problem);
            Assert.False(await db.IpFeedEntries.AnyAsync());
        }

        await ResetAsync();
    }

    private sealed class FailingFor(string url, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.ToString() == url ? throw new InvalidOperationException("not foreseen") : base.SendAsync(request, cancellationToken);
    }
}
