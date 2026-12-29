using System.Net;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Microsoft.Extensions.Time.Testing;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Answers of Action1 that are incomplete, broken or not what Fleeto expects (after 0.9.1): they are failures or unknown values, never an empty
/// list, a good state or an exception that ends the work of the workers.
/// </summary>
public class Action1AnswerTests
{
    private const string Healthy =
        """{"id":"{0}","last_seen":"2026-12-29_08-00-00","subscription_status":"Active","missing_updates":{"critical":0,"other":0}}""";

    private static string Endpoint(string id) => Healthy.Replace("{0}", id, StringComparison.Ordinal);

    private static string Page(IEnumerable<string> items, int? total) =>
        $$"""{"items":[{{string.Join(",", items)}}]{{(total is null ? "" : $",\"total_items\":{total}")}}}""";

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":{}}""")]
    [InlineData("""{"error":"maintenance"}""")]
    [InlineData("""{"items":[],"total_items":3}""")]
    public async Task An_answer_without_a_complete_list_is_a_failure_and_not_an_empty_organization(string body)
    {
        using var client = Create(_ => Answer(body));

        var result = await client.ListEndpointsAsync("org-1");

        Assert.False(result.Ok);
        Assert.False(result.Permanent);
        Assert.False((await client.ListAutomationsAsync("org-1")).Ok);
        Assert.False((await client.ListTenantsAsync()).Ok);
    }

    [Fact]
    public async Task A_list_that_ends_before_the_total_is_a_failure()
    {
        // The second page comes back empty, while Action1 says there are 60 endpoints.
        using var client = Create(r => Answer(From(r) == 0 ? Page(Enumerable.Range(1, 50).Select(i => Endpoint($"e-{i}")), 60) : Page([], 60)));

        var result = await client.ListEndpointsAsync("org-1");

        Assert.False(result.Ok);
        Assert.Contains("50 of 60", result.Message);
    }

    [Fact]
    public async Task More_than_two_thousand_endpoints_are_all_read()
    {
        const int total = 2130;
        using var client = Create(r => Answer(Page(Enumerable.Range(From(r) + 1, Math.Min(50, total - From(r))).Select(i => Endpoint($"e-{i}")), total)));

        var result = await client.ListEndpointsAsync("org-1");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(total, result.Value!.Count);
        Assert.False(result.Partial);
    }

    [Fact]
    public async Task A_list_that_never_ends_is_a_failure_and_not_a_shorter_list()
    {
        using var client = Create(r => Answer(Page(Enumerable.Range(From(r) + 1, 50).Select(i => Endpoint($"e-{i}")), null)));

        var result = await client.ListEndpointsAsync("org-1");

        Assert.False(result.Ok);
        Assert.Contains("Fleeto uses none of it", result.Message);
    }

    [Fact]
    public async Task An_endpoint_listed_twice_or_without_an_id_is_left_out_and_the_list_says_it_is_partial()
    {
        using var client = Create(_ => Answer(Page([Endpoint("e-1"), Endpoint("E-1"), """{"name":"no id"}""", Endpoint("bad\\u0000id"), Endpoint("e-2")], 5)));

        var result = await client.ListEndpointsAsync("org-1");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(["e-1", "e-2"], result.Value!.Select(e => e.Id));
        Assert.True(result.Partial);
    }

    [Theory]
    [InlineData("""{"id":"e-1"}""")]
    [InlineData("""{"id":"e-1","last_seen":"yesterday","subscription_status":"Suspended","missing_updates":"none"}""")]
    [InlineData("""{"id":"e-1","last_seen":5,"subscription_status":null,"missing_updates":{"critical":"0","other":-1}}""")]
    [InlineData("""{"id":"e-1","last_seen":"\ud800","subscription_status":"\ud800","missing_updates":{"critical":1.5,"other":null}}""")]
    public async Task What_Action1_leaves_out_or_words_differently_is_unknown(string item)
    {
        using var client = Create(_ => Answer(Page([item], 1)));

        var endpoint = Assert.Single((await client.ListEndpointsAsync("org-1")).Value!);

        Assert.Null(endpoint.Coverage);
        Assert.Null(endpoint.LastSeenAt);
        Assert.Null(endpoint.MissingCritical);
        Assert.Null(endpoint.MissingOther);
        Assert.False(endpoint.CountsKnown);
    }

    [Fact]
    public async Task One_endpoint_or_automation_without_an_id_is_a_failure_and_only_a_refusal_says_it_is_gone()
    {
        using (var client = Create(_ => Answer("""{"status":"ok"}""")))
        {
            Assert.False((await client.GetEndpointAsync("org-1", "e-1")).Ok);
            Assert.False((await client.GetAutomationAsync("org-1", "a-1")).Ok);
        }

        using (var client = Create(_ => Answer("""{"user_message":"Not found"}""", HttpStatusCode.NotFound)))
        {
            Assert.True(await client.GetEndpointAsync("org-1", "e-1") is { Ok: true, Value: null });
            Assert.True(await client.GetAutomationAsync("org-1", "a-1") is { Ok: true, Value: null });
        }
    }

    [Fact]
    public async Task A_connection_that_breaks_or_stalls_in_the_answer_is_an_ordinary_failure()
    {
        foreach (var broken in new HttpContent[] { new BrokenContent(stall: false), new BrokenContent(stall: true) })
        {
            using var client = Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = broken }, TimeSpan.FromMilliseconds(300));

            var result = await client.ListEndpointsAsync("org-1").WaitAsync(TimeSpan.FromSeconds(20));

            Assert.False(result.Ok);
            Assert.False(result.Permanent);
        }
    }

    [Fact]
    public async Task A_change_whose_answer_got_lost_says_that_its_outcome_is_unknown()
    {
        var changes = new Func<Action1Client, Task<Core.Interfaces.IntegrationResult>>[]
        {
            async c => await c.CreateOrganizationAsync("name", "description"),
            async c => await c.StartDeploymentAsync("org-1", new Action1Deployment("n", "s", ["e-1"], [], false, "", 0, 0)),
            c => c.DeleteEndpointAsync("org-1", "e-1")
        };
        foreach (var change in changes)
        {
            using (var lost = Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new BrokenContent(stall: false) }))
            {
                Assert.True(await change(lost) is { Ok: false, OutcomeUnknown: true });
            }

            using (var gateway = Create(_ => Answer("bad gateway", HttpStatusCode.BadGateway)))
            {
                Assert.True(await change(gateway) is { Ok: false, OutcomeUnknown: true });
            }

            using (var refused = Create(_ => Answer("""{"user_message":"no"}""", HttpStatusCode.Forbidden)))
            {
                Assert.True(await change(refused) is { Ok: false, OutcomeUnknown: false });
            }

            using (var unreachable = Create(_ => throw new HttpRequestException(HttpRequestError.ConnectionError)))
            {
                Assert.True(await change(unreachable) is { Ok: false, OutcomeUnknown: false });
            }
        }

        using var unnamed = Create(_ => Answer("{}"));
        Assert.True(await unnamed.CreateOrganizationAsync("name", "description") is { Ok: false, Permanent: true, OutcomeUnknown: true });
    }

    [Theory]
    [InlineData("""{"access_token":"t","expires_in":"soon"}""")]
    [InlineData("""{"access_token":"t","expires_in":null}""")]
    public async Task A_token_with_an_odd_lifetime_still_works(string token)
    {
        using var client = Create(_ => Answer(Page([], 0)), token: token);

        Assert.True((await client.ListEndpointsAsync("org-1")).Ok);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"details":{"retry_after":"later"}}""")]
    public async Task A_request_to_slow_down_with_an_odd_body_is_still_a_pause(string body)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
        var calls = 0;
        using var client = Create(_ => ++calls == 1 ? Answer(body, HttpStatusCode.TooManyRequests) : Answer(Page([], 0)), time: time);

        var call = client.ListEndpointsAsync("org-1");
        for (var i = 0; i < 100 && !call.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        Assert.True((await call).Ok);
    }

    [Fact]
    public void Only_a_real_CVE_id_is_kept()
    {
        Assert.Equal(["CVE-2026-1001", "CVE-2026-1234567"],
            Action1MissingUpdate.ParseCves("CVE-2026-1001, cve-2026-1234567; CVE-, CVE-2026-1, CVE-2026-<b>1</b>, CVE-26-1001, CVE-2026-1001"));
    }

    private static int From(HttpRequestMessage request) => int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["from"]!);

    private static HttpResponseMessage Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Action1Client Create(Func<HttpRequestMessage, HttpResponseMessage> answer, TimeSpan? timeout = null,
        string token = """{"access_token":"t","expires_in":3600}""", TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        return new Action1Client(new Action1Credentials("api-key@action1.com", "secret"), Action1Region.Europe,
            new RequestBudget(60_000, time, 60_000), time, handler: new Handler(answer, token), timeout: timeout);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer, string token) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/oauth2/token", StringComparison.Ordinal) ? Answer(token) : answer(request));
    }

    /// <summary>A body that stops halfway: the connection breaks, or nothing more ever comes.</summary>
    private sealed class BrokenContent(bool stall) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync("{\"items\":["u8.ToArray(), cancellationToken);
            if (stall)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            throw new IOException("The connection was closed.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
