using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Security;
using Fleeto.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Blocklists (0.7.0, security monitor step 3): a list is read into canonical networks without the ranges the instance uses
/// itself or networks that are too wide, a broken list is refused, and an address on a list is blocked unless it is allowed.
/// </summary>
public sealed class IpFeedRuleTests
{
    [Fact]
    public void A_plain_list_is_read_without_comments_private_ranges_or_networks_that_are_too_wide()
    {
        const string text = """
            # FireHOL level1
            ;comment
            0.0.0.0/8
            10.0.0.0/8
            172.16.0.0/12
            1.10.16.0/20
            81.2.69.160 # a C2 server
            81.2.69.160
            2001:db8::/32
            2a01:4f8:1::/48
            3.0.0.0/6
            not an address
            """;
        var parsed = IpFeedParser.Parse(IpFeedFormat.PlainList, text.Replace("\r", ""));
        Assert.Equal(["1.10.16.0/20", "2a01:4f8:1::/48", "81.2.69.160/32"], parsed.Networks.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(6, parsed.Skipped);
    }

    [Fact]
    public void A_json_list_reads_the_cidr_of_every_line_and_skips_its_metadata()
    {
        const string text = """
            {"cidr":"1.10.16.0/20","sblid":"SBL256894","rir":"apnic"}
            {"cidr":"2.26.75.0/24","sblid":"SBL698389","rir":"ripencc"}
            {"type":"metadata","timestamp":1761000000,"size":2}
            """;
        var parsed = IpFeedParser.Parse(IpFeedFormat.JsonLinesCidr, text.Replace("\r", ""));
        Assert.Equal(2, parsed.Networks.Count);
        Assert.Equal(0, parsed.Skipped);
    }

    [Fact]
    public void A_list_that_shrinks_by_half_or_grows_too_large_is_refused()
    {
        Assert.Null(IpFeedParser.Refusal(0, 1));
        Assert.Null(IpFeedParser.Refusal(50, 1));
        Assert.Null(IpFeedParser.Refusal(1000, 500));
        Assert.NotNull(IpFeedParser.Refusal(1000, 499));
        Assert.NotNull(IpFeedParser.Refusal(0, IpFeeds.MaxEntries + 1));
    }

    [Fact]
    public void An_address_on_a_list_is_blocked_unless_allowed_and_a_block_outranks_a_list()
    {
        var list = new IpBlockList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<IpBlockList>.Instance);
        list.Load([("81.2.69.7/32", IpBlockSource.Manual, null)], ["81.2.69.9/32"], ["81.2.69.0/24", "10.0.0.0/8"]);
        Assert.Equal(1, list.FeedCount);
        Assert.Equal(IpVerdict.BlockedFeed, list.Check(IPAddress.Parse("81.2.69.1")));
        Assert.Equal(IpVerdict.Allowed, list.Check(IPAddress.Parse("81.2.69.9")));
        Assert.Equal(IpVerdict.BlockedManual, list.Check(IPAddress.Parse("81.2.69.7")));
        Assert.Equal(IpVerdict.None, list.Check(IPAddress.Parse("10.1.2.3")));
    }

    [Fact]
    public void A_list_never_refuses_a_network_a_user_signed_in_from_but_a_block_there_still_holds()
    {
        var list = new IpBlockList(null!, new InMemoryNotificationBus(), TimeProvider.System, NullLogger<IpBlockList>.Instance);
        list.Load([("81.2.75.30/32", IpBlockSource.Automatic, null)], [], ["81.2.75.0/24", "81.2.76.0/24", "2a01:4f8:aa::/48"],
            ["81.2.75.0/24", "2a01:4f8:aa:bb::/64"]);
        Assert.Equal(IpVerdict.None, list.Check(IPAddress.Parse("81.2.75.20")));
        Assert.Equal(IpVerdict.BlockedAutomatic, list.Check(IPAddress.Parse("81.2.75.30")));
        Assert.Equal(IpVerdict.BlockedFeed, list.Check(IPAddress.Parse("81.2.76.20")));
        Assert.Equal(IpVerdict.None, list.Check(IPAddress.Parse("2a01:4f8:aa:bb::1")));
        Assert.Equal(IpVerdict.BlockedFeed, list.Check(IPAddress.Parse("2a01:4f8:aa:cc::1")));
    }

    [Fact]
    public void Every_list_of_the_catalog_has_a_source_and_terms()
    {
        Assert.Equal(IpFeeds.All.Count, IpFeeds.All.Select(f => f.Key).Distinct().Count());
        Assert.All(IpFeeds.All, f =>
        {
            Assert.StartsWith("https://", f.TermsUrl);
            Assert.All(f.Urls, u => Assert.StartsWith("https://", u));
            Assert.True(f.Key == IpFeeds.CrowdSec || f.Urls.Count > 0);
        });
        Assert.False(IpFeeds.Find(IpFeeds.CrowdSec)!.DefaultEnabled);
    }

    [Fact]
    public void A_list_that_covers_too_much_of_the_internet_is_refused_however_few_networks_that_takes()
    {
        // Every /8 may be on a list; three together stay below the limit, eight do not.
        Assert.Null(IpFeedParser.Refusal(0, ["45.0.0.0/8", "46.0.0.0/8", "47.0.0.0/8"]));
        var refusal = IpFeedParser.Refusal(0, Enumerable.Range(40, 8).Select(i => $"{i}.0.0.0/8").ToList());
        Assert.Contains("3.1% of all IPv4 addresses", refusal);
        // Two halves in small pieces count the same, and one network inside another counts once.
        Assert.NotNull(IpFeedParser.Refusal(0, Enumerable.Range(0, 1500).Select(i => $"{40 + i / 256}.{i % 256}.0.0/16").ToList()));
        Assert.Null(IpFeedParser.Refusal(0, Enumerable.Range(0, 1000).SelectMany(i => new[] { "45.0.0.0/8", $"45.{i % 256}.{i / 256}.0/24" }).ToList()));
        Assert.Null(IpFeedParser.Refusal(0, ["2a00::/19", "2a01:4f8::/32"]));
        Assert.NotNull(IpFeedParser.Refusal(0, ["2a00::/19", "2a20::/19", "2a40::/19"]));
        // The number of networks still counts too.
        Assert.NotNull(IpFeedParser.Refusal(1000, ["45.1.2.3/32"]));
    }

    [Fact]
    public void A_list_with_too_many_lines_is_refused()
    {
        var error = Assert.Throws<InvalidDataException>(() => IpFeedParser.Parse(IpFeedFormat.PlainList, new string('\n', IpFeeds.MaxLines + 1)));
        Assert.Contains("lines", error.Message);
    }

    [Fact]
    public void A_json_line_with_half_a_character_is_skipped()
    {
        var parsed = IpFeedParser.Parse(IpFeedFormat.JsonLinesCidr, """
            {"cidr":"\ud800"}
            {"cidr":"81.2.69.0/24"}
            """);
        Assert.Equal(["81.2.69.0/24"], parsed.Networks.ToArray());
    }
}
