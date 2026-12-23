using System.Net;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Fleeto.Web.Account;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>Takes the place of the password hash, so a test sees how many run at once and does not spend the memory.</summary>
public sealed class CountingPasswordHasher : IPasswordHasher<ApplicationUser>
{
    private int _running;
    private int _most;

    public TimeSpan Duration { get; set; }
    public int Most => Volatile.Read(ref _most);

    public string HashPassword(ApplicationUser user, string password) => "test:" + password;

    public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
    {
        var running = Interlocked.Increment(ref _running);
        int most;
        while (running > (most = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, running, most) != most)
        {
        }

        try
        {
            if (Duration > TimeSpan.Zero)
            {
                Thread.Sleep(Duration);
            }

            return hashedPassword == "test:" + providedPassword ? PasswordVerificationResult.Success : PasswordVerificationResult.Failed;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}

public sealed class SignInLimitFixture : CrossSiteSignInFixture
{
    public SignInLimitFixture() : base("web_sign_in_limits")
    {
    }

    public CountingPasswordHasher Hasher { get; } = new();

    protected override void Replace(IServiceCollection services) => services.AddSingleton<IPasswordHasher<ApplicationUser>>(Hasher);
}

/// <summary>
/// What anonymous callers can make web do with the sign-in form, from however many addresses: the password checks that run at once, the
/// checks for one IPv6 /48 and the entries in the audit log all have a limit, and what is left out of the audit log is counted there.
/// </summary>
public sealed class SignInLimitTests : IClassFixture<SignInLimitFixture>
{
    private readonly SignInLimitFixture _fixture;

    public SignInLimitTests(SignInLimitFixture fixture) => _fixture = fixture;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string address, string? cookie = null,
        Dictionary<string, string>? form = null, string? site = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(CrossSiteSignInFixture.AddressHeader, address);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (site is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", site);
            request.Headers.Add("Sec-Fetch-Mode", "navigate");
        }

        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }

        return await _fixture.Client.SendAsync(request);
    }

    private async Task<(string Cookie, string Token)> FormAsync()
    {
        using var page = await SendAsync(HttpMethod.Get, "/test/antiforgery", "81.2.80.1");
        return (page.Headers.GetValues("Set-Cookie").Single().Split(';')[0], await page.Content.ReadAsStringAsync());
    }

    private Task<HttpResponseMessage> SignInAsync((string Cookie, string Token) form, string address, string email, string password = "wrong-password") =>
        SendAsync(HttpMethod.Post, "/api/account/login", address, form.Cookie, new Dictionary<string, string>
        {
            ["Email"] = email, ["Password"] = password, ["__RequestVerificationToken"] = form.Token
        });

    private async Task<List<AuditEntry>> FailuresAsync(long after)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.AuditEntries.AsNoTracking().Where(a => a.Action == AuditActions.LoginFailed && a.Id > after).OrderBy(a => a.Id).ToListAsync();
    }

    private async Task<long> LastEntryAsync()
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.AuditEntries.MaxAsync(a => (long?)a.Id) ?? 0;
    }

    [Fact]
    public async Task Only_some_password_checks_run_at_once_whatever_the_number_of_addresses()
    {
        var form = await FormAsync();
        ThreadPool.GetMinThreads(out var workers, out var io);
        // As a pool that has grown under load.
        ThreadPool.SetMinThreads(Math.Max(workers, 64), io);
        _fixture.Hasher.Duration = TimeSpan.FromMilliseconds(100);
        try
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => SignInAsync(form, $"2a00:{i + 1:x}::1", $"nobody-{i}@example.com")));
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.Redirect, a.StatusCode));
        }
        finally
        {
            _fixture.Hasher.Duration = TimeSpan.Zero;
            ThreadPool.SetMinThreads(workers, io);
        }

        Assert.InRange(_fixture.Hasher.Most, 1, Math.Max(1, Environment.ProcessorCount / 2));
    }

    [Fact]
    public async Task The_networks_of_one_48_share_a_limit_and_others_keep_theirs()
    {
        var form = await FormAsync();
        var statuses = new List<HttpStatusCode>();
        for (var network = 0; network < 15; network++)
        {
            for (var i = 0; i < 10; i++)
            {
                using var attempt = await SignInAsync(form, $"2a01:7:7:{network:x}::1", $"nobody-{network}-{i}@example.com");
                statuses.Add(attempt.StatusCode);
            }
        }

        Assert.Equal(HttpStatusCode.Redirect, statuses[0]);
        Assert.InRange(statuses.Count(s => s == HttpStatusCode.Redirect), 10, 100);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);

        using var other = await SignInAsync(form, "2a01:7:8::1", "nobody@example.com");
        Assert.Equal("/account/login?error=invalid", other.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Failed_sign_ins_from_many_addresses_do_not_fill_the_audit_log()
    {
        var form = await FormAsync();
        // Leaves the period of the other tests.
        _fixture.Database.Time.Advance(TimeSpan.FromMinutes(30));
        var before = await LastEntryAsync();
        for (var i = 0; i < 250; i++)
        {
            using var attempt = await SignInAsync(form, $"81.3.{i / 200}.{i % 200 + 1}", $"nobody-{i}@example.com");
            Assert.Equal(HttpStatusCode.Redirect, attempt.StatusCode);
        }

        Assert.InRange((await FailuresAsync(before)).Count, 10, 100);

        // An attempt on an account that exists is still written, however many came before on accounts that do not.
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        using var known = await SignInAsync(form, "81.3.9.9", user.Email!);
        Assert.Contains(await FailuresAsync(before), a => a.ActorId == user.Id.ToString());

        // What was left out is counted in one entry, without the address or the name of any of them.
        await _fixture.Services.GetRequiredService<FailedAttemptAudit>().FlushAsync(all: true);
        var summary = Assert.Single(await FailuresAsync(before), a => a.IpAddress is null);
        Assert.Equal("unknown", summary.ActorName);
        using var details = System.Text.Json.JsonDocument.Parse(summary.DetailsJson);
        var counts = details.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(("150", "150"), (counts["NotRecorded"], counts["Addresses"]));
    }

    [Fact]
    public async Task A_callback_of_microsoft_the_caller_made_up_counts_as_a_failed_sign_in()
    {
        await _fixture.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.EntraSignIn, new EntraSignInSettings
        {
            Enabled = true, TenantId = "11111111-2222-3333-4444-555555555555", ClientId = "66666666-7777-8888-9999-000000000000",
            ClientSecret = "secret-value", ClientSecretExpiresAt = _fixture.Database.Time.GetUtcNow().UtcDateTime.AddDays(90)
        }, encrypted: true, userId: null);
        var form = await FormAsync();
        const string attacker = "81.4.1.1";
        const string person = "81.4.1.2";
        foreach (var (address, site) in new[] { (attacker, (string?)null), (person, "cross-site") })
        {
            using var start = await SendAsync(HttpMethod.Post, "/api/account/entra/start", address, form.Cookie,
                new Dictionary<string, string> { ["__RequestVerificationToken"] = form.Token });
            var cookie = start.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(EntraSignInEndpoints.CookieName, StringComparison.Ordinal)).Split(';')[0];
            Assert.StartsWith("https://login.microsoftonline.com/", start.Headers.Location?.ToString());
            for (var i = 0; i < SecurityRules.BruteForceAttempts; i++)
            {
                using var back = await SendAsync(HttpMethod.Get, EntraSignIn.CallbackPath + (i % 2 == 0 ? "?error=x" : "?code=x&state=x"), address, cookie, site: site);
                Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
            }
        }

        // One started sign-in, used again and again: only the caller that sends this itself is blocked, not a browser that comes from Microsoft.
        Assert.True(BruteForce(attacker)?.Block);
        Assert.False(BruteForce(person)?.Block);
    }

    private SecurityFinding? BruteForce(string address) => SecurityRules.Evaluate(new SecurityEvidence(DateTime.UtcNow,
        [.. _fixture.Services.GetRequiredService<SecuritySignalRecorder>().Current().Where(p => p.Key.Network == address + "/32")
            .Select(p => new SignalCount(p.Key.Kind, p.Key.Network, p.Value, p.Value, p.Value, p.Key.Subject == SecuritySignal.CrossSiteSubject))],
        [], [], [], null)).SingleOrDefault(f => f.Kind == SecurityIncidentKind.BruteForce);
}
