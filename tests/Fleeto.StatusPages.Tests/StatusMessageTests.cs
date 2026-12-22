using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Xunit;

namespace Fleeto.StatusPages.Tests;

public class StatusMessageTests
{
    private const string ClientPath = "client-abcdefghijklmnopqrstuvwxyz";
    private static readonly DateTime Now = new(2026, 12, 19, 13, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly HashSet<string> Domains = ["uptime.example.be"];

    internal static PageContent Content(params PageComponent[] components) => new()
    {
        Language = PageLanguage.English,
        TimeZone = "Europe/Brussels",
        Title = "Services",
        Look = new PageLook { Name = "Example", Accent = "#0F766E" },
        Components = components,
    };

    private static PageEntry Page(PageContent? content = null, string path = ClientPath, string host = "uptime.example.be")
    {
        var (text, hash) = StatusProtocol.Pack(content ?? Content());
        return new PageEntry { Id = Guid.NewGuid(), Host = host, Path = path, Hash = hash, Content = text };
    }

    private static StatusMessage Snapshot(params PageEntry[] pages) => new()
    {
        Format = 1,
        InstanceId = Instance,
        SentAt = Now,
        Kind = StatusMessageKind.Snapshot,
        Pages = pages,
    };

    private static string? Refuse(StatusMessage message, DateTime? last = null) =>
        StatusMessageRules.Refuse(message, Instance, "status.example.net", Domains, last, Now);

    [Fact]
    public void A_valid_snapshot_is_the_same_after_the_journey_and_accepted()
    {
        var read = StatusProtocol.Deserialize<StatusMessage>(StatusProtocol.Serialize(Snapshot(Page(), Page(path: ""))));
        Assert.NotNull(read);
        Assert.Equal(DateTimeKind.Utc, read.SentAt.Kind);
        Assert.Equal(2, read.Pages.Count);
        Assert.Null(Refuse(read));
    }

    [Fact]
    public void Unknown_fields_are_ignored()
    {
        var json = Encoding.UTF8.GetString(StatusProtocol.Serialize(Snapshot()));
        var read = StatusProtocol.Deserialize<StatusMessage>(Encoding.UTF8.GetBytes(json.Insert(1, "\"later\":{\"a\":1},")));
        Assert.NotNull(read);
        Assert.Null(Refuse(read));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"format\":1,\"format\":1}")]
    public void Malformed_messages_are_not_read(string json) =>
        Assert.Null(StatusProtocol.Deserialize<StatusMessage>(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Null_for_a_list_or_an_unknown_kind_is_not_read()
    {
        var json = Encoding.UTF8.GetString(StatusProtocol.Serialize(Snapshot()));
        Assert.Null(StatusProtocol.Deserialize<StatusMessage>(Encoding.UTF8.GetBytes(json.Replace("\"pages\":[]", "\"pages\":null"))));
        Assert.Null(StatusProtocol.Deserialize<StatusMessage>(Encoding.UTF8.GetBytes(json.Replace("\"snapshot\"", "\"other\""))));
    }

    [Fact]
    public void A_signature_covers_the_exact_body_and_belongs_to_one_key()
    {
        var key = new Ed25519PrivateKeyParameters(new SecureRandom());
        var publicKey = key.GeneratePublicKey().GetEncoded();
        var other = new Ed25519PrivateKeyParameters(new SecureRandom()).GeneratePublicKey().GetEncoded();
        var body = StatusProtocol.Serialize(Snapshot());
        var signature = StatusProtocol.Sign(key.GetEncoded(), body);

        Assert.True(StatusProtocol.Verify(publicKey, body, signature));
        Assert.False(StatusProtocol.Verify(other, body, signature));
        Assert.False(StatusProtocol.Verify([], body, signature));
        body[^2] ^= 1;
        Assert.False(StatusProtocol.Verify(publicKey, body, signature));
    }

    [Fact]
    public void A_replayed_older_or_badly_timed_message_is_refused()
    {
        Assert.NotNull(Refuse(Snapshot(), Now));
        Assert.NotNull(Refuse(Snapshot(), Now.AddSeconds(1)));
        Assert.Null(Refuse(Snapshot(), Now.AddSeconds(-1)));
        Assert.NotNull(Refuse(Snapshot() with { SentAt = Now.AddMinutes(-6) }));
        Assert.NotNull(Refuse(Snapshot() with { SentAt = Now.AddMinutes(6) }));
        Assert.NotNull(Refuse(Snapshot() with { InstanceId = Guid.NewGuid() }));
        Assert.NotNull(Refuse(Snapshot() with { Format = 2 }));
    }

    [Theory]
    [InlineData("client1")]
    [InlineData("../client-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("Client-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("client-abcdefghijklmnopqrstuvwxyz\n")]
    public void An_address_without_a_secret_or_with_other_characters_is_refused_and_not_repeated(string path)
    {
        var reason = Refuse(Snapshot(Page(path: path)));
        Assert.NotNull(reason);
        Assert.DoesNotContain(path, reason);
    }

    [Fact]
    public void One_wrong_page_refuses_the_whole_message()
    {
        Assert.NotNull(Refuse(Snapshot(Page(), Page(host: "uptime.other.be", path: ""))));
        Assert.NotNull(Refuse(Snapshot(Page(), Page())));
        Assert.NotNull(Refuse(Snapshot(Page() with { Hash = new string('0', 64) })));
        Assert.NotNull(Refuse(Snapshot(Page(Content() with { TimeZone = "Mars/Base" }))));
        Assert.NotNull(Refuse(Snapshot(Page(Content() with { Title = "a\u202Eb" }))));
        Assert.NotNull(Refuse(Snapshot(Page(Content() with { Look = new PageLook { Name = "X", Accent = "red;}" } }))));
    }

    [Theory]
    [InlineData("UTC", true)]
    [InlineData("Europe/Brussels", true)]
    [InlineData("Etc/GMT+1", true)]
    [InlineData("America/Argentina/Buenos_Aires", true)]
    [InlineData("", false)]
    [InlineData("/etc/localtime", false)]
    [InlineData("./Europe/Brussels", false)]
    [InlineData("../zoneinfo/Europe/Brussels", false)]
    [InlineData("Europe//Brussels", false)]
    [InlineData("Romance Standard Time", false)]
    [InlineData("C:\\zones\\UTC", false)]
    [InlineData("UTC\n", false)]
    public void A_time_zone_is_the_name_of_a_zone_and_never_a_path(string zone, bool valid)
    {
        Assert.Equal(valid, StatusMessageRules.IsTimeZoneName(zone));
        Assert.Equal(valid, Refuse(Snapshot(Page(Content() with { TimeZone = zone }))) is null);
    }

    [Fact]
    public void A_logo_is_judged_by_its_bytes()
    {
        Assert.Null(StatusMessageRules.LogoType(Convert.ToBase64String("<svg onload=alert(1)>"u8)));
        Assert.Null(StatusMessageRules.LogoType("not base64"));
        Assert.Equal("image/png", StatusMessageRules.LogoType(Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00])));
        Assert.Equal("image/jpeg", StatusMessageRules.LogoType(Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0])));
    }

    [Theory]
    [InlineData(TargetKind.Http, "https://www.example.be/", null, true)]
    [InlineData(TargetKind.Http, "https://user:pass@example.be/", null, false)]
    [InlineData(TargetKind.Http, "file:///etc/passwd", null, false)]
    [InlineData(TargetKind.Http, "https://example.be/", 22, false)]
    [InlineData(TargetKind.Tcp, "mail.example.be", 25, true)]
    [InlineData(TargetKind.Tcp, "mail.example.be", null, false)]
    [InlineData(TargetKind.Tcp, "mail.example.be", 70000, false)]
    [InlineData(TargetKind.Ping, "203.0.113.5", null, true)]
    [InlineData(TargetKind.Ping, "-c 5", null, false)]
    public void A_target_is_one_url_one_port_or_one_address(TargetKind kind, string address, int? port, bool valid) =>
        Assert.Equal(valid, StatusMessageRules.IsTarget(new MeasuringTarget { Id = Guid.NewGuid(), Kind = kind, Address = address, Port = port }));
}
