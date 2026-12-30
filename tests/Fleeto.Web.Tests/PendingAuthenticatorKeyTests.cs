using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Settings;
using Fleeto.Web.Account;
using Fleeto.Web.Components.Pages.Account;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;

/// <summary>
/// A test server with the authentication of Program, the real account endpoints and the real two-factor setup page, so a test can
/// sign in and set up an authenticator the way a browser does. Test only: an antiforgery token for the sign-in forms and a
/// "who am I" that needs completed two-factor authentication.
/// </summary>
public sealed class PendingKeyFixture : WebFixtureBase
{
    public const string VisitorAddress = "81.2.78.44";
    private WebApplication? _app;

    public PendingKeyFixture() : base("web_pending_key")
    {
    }

    protected override async Task<IServiceProvider> BuildServicesAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        AddServices(builder.Services);
        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = IdentityConstants.ApplicationScheme;
            options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
            options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
        }).AddIdentityCookies();
        new IdentityBuilder(typeof(ApplicationUser), typeof(ApplicationRole), builder.Services).AddSignInManager();
        builder.Services.ConfigureApplicationCookie(options => options.LoginPath = "/account/login");
        builder.Services.AddAuthorization();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddRazorComponents();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
        builder.Services.AddRateLimiter(options =>
            options.AddPolicy(AccountEndpoints.AuthRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));

        _app = builder.Build();
        // The test server has no connection and so no address of the visitor.
        _app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(VisitorAddress);
            return next(context);
        });
        _app.UseRouting();
        _app.UseRateLimiter();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseMiddleware<TwoFactorEnforcementMiddleware>();
        _app.UseAntiforgery();
        _app.MapAccountEndpoints();
        _app.MapEntraSignInEndpoints();
        _app.MapGet("/account/setup-2fa", () => new RazorComponentResult<SetupTwoFactor>()).RequireAuthorization();
        // As the sign-in page: the token belongs to the session of the browser, if it has one.
        _app.MapGet("/test/antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!)).AllowAnonymous();
        _app.MapGet("/test/whoami", (HttpContext context) => Results.Text(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!))
            .RequireAuthorization().RequireCompletedTwoFactor();
        await _app.StartAsync();
        return _app.Services;
    }

    public PendingKeyBrowser NewBrowser() => new(_app!.GetTestServer().CreateHandler());

    public override async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        await Database.DisposeAsync();
    }
}

/// <summary>One browser: its own cookies, no automatic redirects.</summary>
public sealed class PendingKeyBrowser(HttpMessageHandler handler) : IDisposable
{
    private readonly HttpClient _client = new(handler) { BaseAddress = new Uri("https://localhost/") };
    private readonly Dictionary<string, string> _cookies = [];

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        var response = await _client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var pair in values.Select(v => v.Split(';')[0].Split('=', 2)))
            {
                if (pair[1].Length == 0)
                {
                    _cookies.Remove(pair[0]);
                }
                else
                {
                    _cookies[pair[0]] = pair[1];
                }
            }
        }

        return response;
    }

    /// <summary>Posts a sign-in form and returns where the server sends the browser.</summary>
    public async Task<string?> PostAnonymousAsync(string path, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = await (await SendAsync(HttpMethod.Get, "/test/antiforgery")).Content.ReadAsStringAsync();
        return (await SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(form))).Headers.Location?.OriginalString;
    }

    public Task<string?> SignInAsync(string email, string password) =>
        PostAnonymousAsync("/api/account/login", new() { ["Email"] = email, ["Password"] = password });

    public Task<string?> TwoFactorAsync(string key) =>
        PostAnonymousAsync("/api/account/two-factor", new() { ["Code"] = PendingAuthenticatorKeyTests.Totp(key) });

    /// <summary>Opens the real setup page; returns the key it shows and the antiforgery token of its form.</summary>
    public async Task<(string Key, string Token)> OpenSetupPageAsync()
    {
        var response = await SendAsync(HttpMethod.Get, "/account/setup-2fa");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var key = Regex.Match(html, "id=\"setup-key\"[^>]*>([^<]+)<");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
        Assert.True(key.Success && token.Success, "The setup page shows no key or no form.");
        return (key.Groups[1].Value.Replace(" ", string.Empty, StringComparison.Ordinal), WebUtility.HtmlDecode(token.Groups[1].Value));
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// An authenticator key that is not enrolled yet belongs to the sign-in it was made for: somebody who signed in earlier with only the
/// password (or only the first factor at Microsoft) never knows the key the user enrolls later, and its session cannot read it.
/// </summary>
public sealed class PendingAuthenticatorKeyTests(PendingKeyFixture fixture) : IClassFixture<PendingKeyFixture>
{
    private const string TenantId = "11111111-2222-3333-4444-555555555555";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_key_seen_by_an_earlier_password_session_is_worthless_after_the_user_enrolled(bool newPasswordInBetween)
    {
        var (userId, email, password) = await NewUserAsync();
        using var other = fixture.NewBrowser();
        Assert.Equal("/account/setup-2fa", await other.SignInAsync(email, password));
        var (notedKey, _) = await other.OpenSetupPageAsync();

        if (newPasswordInBetween)
        {
            password = NewPassword();
            var changed = await Users.SetPasswordAsync(WebFixtureBase.Admin(), userId, password);
            Assert.True(changed.Success, changed.Problem);
        }

        using var user = fixture.NewBrowser();
        Assert.Equal("/account/setup-2fa", await user.SignInAsync(email, password));
        var enrolledKey = await EnrollAsync(user);

        using var later = fixture.NewBrowser();
        Assert.Equal("/account/two-factor", await later.SignInAsync(email, password));
        Assert.Equal("/account/two-factor?error=invalid", await later.TwoFactorAsync(notedKey));
        Assert.NotEqual(HttpStatusCode.OK, (await later.SendAsync(HttpMethod.Get, "/test/whoami")).StatusCode);

        // The user signs in with the key of the enrollment.
        await fixture.ForgetUsedCodesAsync(userId);
        Assert.Equal("/", await later.TwoFactorAsync(enrolledKey));
        Assert.Equal(userId.ToString(), await (await later.SendAsync(HttpMethod.Get, "/test/whoami")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_new_sign_in_closes_the_setup_page_for_earlier_sessions_and_a_reload_keeps_the_key()
    {
        var (_, email, password) = await NewUserAsync();
        using var other = fixture.NewBrowser();
        Assert.Equal("/account/setup-2fa", await other.SignInAsync(email, password));
        await other.OpenSetupPageAsync();

        using var user = fixture.NewBrowser();
        Assert.Equal("/account/setup-2fa", await user.SignInAsync(email, password));
        var (key, _) = await user.OpenSetupPageAsync();

        await AssertSetupPageClosedAsync(other);
        Assert.Equal(key, (await user.OpenSetupPageAsync()).Key);
        Assert.Equal(key, await EnrollAsync(user));
    }

    [Fact]
    public async Task A_password_set_by_an_admin_removes_a_pending_key_and_keeps_an_enrolled_one()
    {
        var (userId, email, password) = await NewUserAsync();
        using var user = fixture.NewBrowser();
        Assert.Equal("/account/setup-2fa", await user.SignInAsync(email, password));
        await user.OpenSetupPageAsync();
        password = NewPassword();
        Assert.True((await Users.SetPasswordAsync(WebFixtureBase.Admin(), userId, password)).Success);
        Assert.False(await HasKeyAsync(userId));

        Assert.Equal("/account/setup-2fa", await user.SignInAsync(email, password));
        var key = await EnrollAsync(user);
        password = NewPassword();
        Assert.True((await Users.SetPasswordAsync(WebFixtureBase.Admin(), userId, password)).Success);
        using var later = fixture.NewBrowser();
        Assert.Equal("/account/two-factor", await later.SignInAsync(email, password));
        await fixture.ForgetUsedCodesAsync(userId);
        Assert.Equal("/", await later.TwoFactorAsync(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_key_seen_after_only_the_first_factor_at_Microsoft_is_not_the_one_a_later_sign_in_gets(bool leftToMicrosoft)
    {
        var objectId = await LinkedUserAsync();
        using var other = fixture.NewBrowser();
        Assert.Equal("/account/setup-2fa", await EntraSignInAsync(other, objectId, mfaProven: false));
        var (notedKey, _) = await other.OpenSetupPageAsync();

        await ConfigureEntraAsync(leftToMicrosoft);
        using var user = fixture.NewBrowser();
        Assert.Equal(leftToMicrosoft ? "/" : "/account/setup-2fa", await EntraSignInAsync(user, objectId, mfaProven: leftToMicrosoft));
        if (leftToMicrosoft)
        {
            Assert.Equal("/account/setup-2fa", await ConfirmAsync(user, objectId, fixture.Database.Time.GetUtcNow()));
        }

        var (key, _) = await user.OpenSetupPageAsync();

        Assert.NotEqual(notedKey, key);
        await AssertSetupPageClosedAsync(other);
        Assert.Equal(key, await EnrollAsync(user, leftToMicrosoft ? null : await SetupCodeAsync(await UserIdAsync(objectId))));
    }

    /// <summary>
    /// Web learns from the workers what Microsoft said, so while Fleeto asks its own code that word is never enough: not to come in without
    /// it, and not to set up the authenticator the code comes from.
    /// </summary>
    [Fact]
    public async Task While_Fleeto_asks_its_own_code_a_linked_user_sets_up_its_first_authenticator_only_with_a_code_of_an_admin()
    {
        var objectId = await LinkedUserAsync();
        var userId = await UserIdAsync(objectId);
        using var browser = fixture.NewBrowser();
        Assert.Equal("/account/setup-2fa", await EntraSignInAsync(browser, objectId, mfaProven: true));
        Assert.Contains("name=\"SetupCode\"", await (await browser.SendAsync(HttpMethod.Get, "/account/setup-2fa")).Content.ReadAsStringAsync());

        const string refused = "/account/setup-2fa?error=setupcode";
        Assert.Equal(refused, await SetUpAsync(browser, null));
        Assert.Equal(refused, await SetUpAsync(browser, "AAAAA-AAAAA-AAAAA-AAAAA"));

        // A newer code replaces an earlier one, and a code of somebody else is worth nothing.
        var earlier = await SetupCodeAsync(userId);
        var expired = await SetupCodeAsync(userId);
        Assert.Equal(refused, await SetUpAsync(browser, earlier));
        Assert.Equal(refused, await SetUpAsync(browser, await SetupCodeAsync(await UserIdAsync(await LinkedUserAsync()))));

        async Task SetExpiryAsync(DateTimeOffset at)
        {
            await using var db = fixture.Database.DbFactory.CreateSystem();
            var token = await db.UserTokens.SingleAsync(t => t.UserId == userId && t.Name == "AuthenticatorSetupCode");
            token.Value = token.Value!.Split('|')[0] + "|" + at.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            await db.SaveChangesAsync();
        }

        var now = fixture.Database.Time.GetUtcNow();
        await SetExpiryAsync(now.AddSeconds(-1));
        Assert.Equal(refused, await SetUpAsync(browser, expired));
        // Longer than a code ever works: the clock was wrong when it was made.
        await SetExpiryAsync(now.AddDays(30));
        Assert.Equal(refused, await SetUpAsync(browser, expired));

        // Linked to another account in between: the code was for the person of the earlier link.
        var code = await SetupCodeAsync(userId);
        await using (var db = fixture.Database.DbFactory.CreateSystem())
        {
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraObjectId, Guid.NewGuid()));
            Assert.Equal(refused, await SetUpAsync(browser, code));
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraObjectId, objectId));
            Assert.False(await db.Users.Where(u => u.Id == userId).Select(u => u.TwoFactorEnabled).SingleAsync());
            var stored = await db.UserTokens.Where(t => t.UserId == userId && t.Name == "AuthenticatorSetupCode").Select(t => t.Value).SingleAsync();
            Assert.DoesNotContain(code.Replace("-", string.Empty, StringComparison.Ordinal), stored);
        }

        // A wrong code of the app does not use the setup code up. Typed without hyphens and in lower case it works, once.
        Assert.Equal("/account/setup-2fa?error=invalid", await SetUpAsync(browser, code, appCode: "abcdef"));
        await EnrollAsync(browser, code.Replace("-", " ", StringComparison.Ordinal).ToLowerInvariant());
        await using (var db = fixture.Database.DbFactory.CreateSystem())
        {
            Assert.False(await db.UserTokens.AnyAsync(t => t.UserId == userId && t.Name == "AuthenticatorSetupCode"));
            var entries = await db.AuditEntries.Where(a => a.TargetId == userId.ToString() && a.Action == Core.Interfaces.AuditActions.AuthenticatorSetupCodeCreated).ToListAsync();
            Assert.NotEmpty(entries);
            Assert.All(entries, e => Assert.DoesNotContain(code, e.DetailsJson));
        }

        // Later, a token that proves two factors still gets the question for the code of Fleeto.
        using var later = fixture.NewBrowser();
        Assert.Equal("/account/two-factor", await EntraSignInAsync(later, objectId, mfaProven: true));
    }

    [Fact]
    public async Task A_setup_code_is_made_only_for_a_linked_user_that_needs_one()
    {
        var userId = await UserIdAsync(await LinkedUserAsync());
        var admin = WebFixtureBase.Admin();
        async Task RefusedAsync(Caller caller, Guid id, string because)
        {
            var result = await Users.CreateAuthenticatorSetupCodeAsync(caller, id);
            Assert.False(result.Success);
            Assert.Contains(because, result.Problem);
        }

        await RefusedAsync(admin with { UserId = userId }, userId, "yourself");
        await RefusedAsync(new Caller(Guid.NewGuid(), "Tess", "tess@test.example", [FleetoRoles.Technician], SystemClientScope.Instance, "127.0.0.1"), userId, ServiceResult.ForbiddenProblem);
        await RefusedAsync(admin, (await NewUserAsync()).Id, "needs no setup code");
        await RefusedAsync(admin, Guid.NewGuid(), "no longer exists");

        await ConfigureEntraAsync(leftToMicrosoft: true);
        await RefusedAsync(admin, userId, "needs no setup code");
        await ConfigureEntraAsync(leftToMicrosoft: false);
        await SetupCodeAsync(userId);
        await using (var db = fixture.Database.DbFactory.CreateSystem())
        {
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.TwoFactorEnabled, true));
        }

        await RefusedAsync(admin, userId, "already has an authenticator");
    }

    /// <summary>
    /// The code of the authenticator is an extra proof on top of a session. A session that already has full access through Microsoft gets
    /// an authenticator only after its person signed in there again, and only with the time of that in the token.
    /// </summary>
    [Fact]
    public async Task A_session_with_the_second_factor_from_Microsoft_sets_up_an_authenticator_only_after_a_new_sign_in()
    {
        var objectId = await LinkedUserAsync(leftToMicrosoft: true);
        using var browser = fixture.NewBrowser();
        Assert.Equal("/", await EntraSignInAsync(browser, objectId, mfaProven: true));

        async Task AssertNoSetupAsync()
        {
            var page = await (await browser.SendAsync(HttpMethod.Get, "/account/setup-2fa")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("setup-key", page);
            Assert.Contains("/api/account/entra/confirm", page);
            Assert.Equal("/account/setup-2fa", await browser.PostAnonymousAsync("/api/account/setup-2fa", new() { ["Code"] = "123456", ["Setup"] = "0" }));
        }

        await AssertNoSetupAsync();
        var started = fixture.Database.Time.GetUtcNow();
        Assert.Equal("/account/setup-2fa?error=noauthtime", await ConfirmAsync(browser, objectId, null));
        await AssertNoSetupAsync();
        // The session at Microsoft was reused.
        Assert.Equal("/account/setup-2fa?error=notfresh", await ConfirmAsync(browser, objectId, started.AddHours(-1)));
        await AssertNoSetupAsync();
        Assert.Equal("/account/setup-2fa?error=other", await ConfirmAsync(browser, await LinkedUserAsync(leftToMicrosoft: true), fixture.Database.Time.GetUtcNow().AddSeconds(5)));
        await AssertNoSetupAsync();

        Assert.Equal("/account/setup-2fa", await ConfirmAsync(browser, objectId, fixture.Database.Time.GetUtcNow().AddSeconds(5)));
        await EnrollAsync(browser);
    }

    /// <summary>One code counts once for the account: what set the authenticator up, or signed in, does nothing else.</summary>
    [Fact]
    public async Task A_code_is_used_once_by_the_account_whatever_for()
    {
        var (userId, email, password) = await NewUserAsync();
        using var first = fixture.NewBrowser();
        await first.SignInAsync(email, password);
        var key = await EnrollAsync(first);
        // The code of the set-up may have been of the step before, so a code of now is used once to be sure.
        using var second = fixture.NewBrowser();
        Assert.Equal("/account/two-factor", await second.SignInAsync(email, password));
        var code = await fixture.NewCodeAsync(userId);
        Assert.Equal("/", await second.PostAnonymousAsync("/api/account/two-factor", new() { ["Code"] = code }));

        using var third = fixture.NewBrowser();
        Assert.Equal("/account/two-factor", await third.SignInAsync(email, password));
        Assert.Equal("/account/two-factor?error=used", await third.PostAnonymousAsync("/api/account/two-factor", new() { ["Code"] = code }));
        var caller = new Caller(userId, "New user", email, [FleetoRoles.Admin], SystemClientScope.Instance, "127.0.0.1");
        var scopes = fixture.Services.GetRequiredService<IServiceScopeFactory>();
        Assert.Contains("already used", await FreshTotp.VerifyAsync(scopes, caller, code, "A test", fixture.Database.Time.GetUtcNow()));

        // The other way round: a code that proved an action does not sign in.
        code = await fixture.NewCodeAsync(userId);
        Assert.Null(await FreshTotp.VerifyAsync(scopes, caller, code, "A test", fixture.Database.Time.GetUtcNow()));
        Assert.Equal("/account/two-factor?error=used", await third.PostAnonymousAsync("/api/account/two-factor", new() { ["Code"] = code }));
        Assert.NotEmpty(key);
    }

    [Fact]
    public async Task A_complete_sign_in_with_Microsoft_leaves_the_other_sessions_of_the_user_alone()
    {
        var objectId = await LinkedUserAsync(leftToMicrosoft: true);
        using var first = fixture.NewBrowser();
        using var second = fixture.NewBrowser();
        Assert.Equal("/", await EntraSignInAsync(first, objectId, mfaProven: true));
        Assert.Equal("/", await EntraSignInAsync(second, objectId, mfaProven: true));
        Assert.Equal(HttpStatusCode.OK, (await first.SendAsync(HttpMethod.Get, "/test/whoami")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.SendAsync(HttpMethod.Get, "/test/whoami")).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finished_sign_in_with_Microsoft_remembers_the_network_as_one_with_a_password_does(bool leftToMicrosoft)
    {
        var objectId = await LinkedUserAsync(leftToMicrosoft);
        using var browser = fixture.NewBrowser();
        Assert.Equal(leftToMicrosoft ? "/" : "/account/setup-2fa", await EntraSignInAsync(browser, objectId, mfaProven: false));
        await using var db = fixture.Database.DbFactory.CreateSystem();
        var userId = await db.Users.Where(u => u.EntraObjectId == objectId).Select(u => u.Id).SingleAsync();
        Assert.Equal("81.2.78.0/24", await db.UserSignInNetworks.Where(n => n.UserId == userId).Select(n => n.Network).SingleOrDefaultAsync());
    }

    private UserAdminService Users => fixture.Services.GetRequiredService<UserAdminService>();

    private async Task<(Guid Id, string Email, string Password)> NewUserAsync()
    {
        var email = $"new-user-{Guid.NewGuid():N}@test.example";
        var password = NewPassword();
        var created = await Users.CreateAsync(WebFixtureBase.Admin(), email, "New user", password, [FleetoRoles.Technician]);
        Assert.True(created.Success, created.Problem);
        return (created.Value, email, password);
    }

    /// <summary>A user linked to an Entra ID account, without an authenticator, on an instance with the sign-in switched on.</summary>
    private async Task<Guid> LinkedUserAsync(bool leftToMicrosoft = false)
    {
        await ConfigureEntraAsync(leftToMicrosoft);
        var (userId, _, _) = await NewUserAsync();
        var objectId = Guid.NewGuid();
        await using var db = fixture.Database.DbFactory.CreateSystem();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.EntraObjectId, objectId).SetProperty(u => u.EntraTenantId, TenantId).SetProperty(u => u.PasswordHash, (string?)null));
        return objectId;
    }

    private Task ConfigureEntraAsync(bool leftToMicrosoft) =>
        fixture.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.EntraSignIn, new EntraSignInSettings
        {
            Enabled = true,
            TenantId = TenantId,
            ClientId = "66666666-7777-8888-9999-000000000000",
            ClientSecret = "secret-value",
            ClientSecretExpiresAt = fixture.Database.Time.GetUtcNow().UtcDateTime.AddDays(90),
            MicrosoftHandlesSecondFactor = leftToMicrosoft
        }, encrypted: true, userId: null);

    private async Task<Guid> UserIdAsync(Guid objectId)
    {
        await using var db = fixture.Database.DbFactory.CreateSystem();
        return await db.Users.Where(u => u.EntraObjectId == objectId).Select(u => u.Id).SingleAsync();
    }

    private async Task<string> SetupCodeAsync(Guid userId)
    {
        var created = await Users.CreateAuthenticatorSetupCodeAsync(WebFixtureBase.Admin(), userId);
        Assert.True(created.Success, created.Problem);
        return created.Value!;
    }

    /// <summary>Signs in through the real endpoints; the test takes the place of Microsoft and of the workers that read its token.</summary>
    private Task<string?> EntraSignInAsync(PendingKeyBrowser browser, Guid objectId, bool mfaProven) =>
        AtMicrosoftAsync(browser, "/api/account/entra/start", objectId, mfaProven, null);

    /// <summary>Signs in with Microsoft again from the setup page; <paramref name="signedInAt"/> is what the token says about the time.</summary>
    private Task<string?> ConfirmAsync(PendingKeyBrowser browser, Guid objectId, DateTimeOffset? signedInAt) =>
        AtMicrosoftAsync(browser, "/api/account/entra/confirm", objectId, true, signedInAt);

    private async Task<string?> AtMicrosoftAsync(PendingKeyBrowser browser, string path, Guid objectId, bool mfaProven, DateTimeOffset? signedInAt)
    {
        var authorize = await browser.PostAnonymousAsync(path, []);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(authorize!).Query);
        var callback = browser.SendAsync(HttpMethod.Get, $"{EntraSignIn.CallbackPath}?code=test-code&state={Uri.EscapeDataString(query["state"]!)}");
        var claims = new SignInClaims(objectId.ToString(), TenantId, "user@test.example", "User", mfaProven, query["nonce"]) { AuthenticatedAt = signedInAt };
        // A slow computer is not a failure, so the limit is wide.
        var answered = false;
        var waiting = Stopwatch.StartNew();
        while (!callback.IsCompleted && waiting.Elapsed < TimeSpan.FromMinutes(1))
        {
            await using var db = fixture.Database.DbFactory.CreateSystem();
            if (await db.SignInExchanges.SingleOrDefaultAsync(e => e.State == SignInExchangeState.Requested) is { } exchange)
            {
                exchange.EncryptedClaims = SignInExchangeContents.ProtectClaims(fixture.Database.SecretProtector, exchange.Id, claims);
                exchange.State = SignInExchangeState.Completed;
                await db.SaveChangesAsync();
                answered = true;
            }

            // Web polls the row by the clock of the test. Before the answer is there, moving it would only use up the time web waits.
            if (answered)
            {
                fixture.Database.Time.Advance(TimeSpan.FromMilliseconds(50));
            }

            await Task.Delay(20);
        }

        return (await callback.WaitAsync(TimeSpan.FromSeconds(10))).Headers.Location?.OriginalString;
    }

    private static async Task<string> EnrollAsync(PendingKeyBrowser browser, string? setupCode = null)
    {
        var (key, _) = await browser.OpenSetupPageAsync();
        Assert.Equal("/account/recovery-codes", await SetUpAsync(browser, setupCode));
        return key;
    }

    /// <summary>Sends the form of the setup page with the code the app shows, or <paramref name="appCode"/>; returns where it leads.</summary>
    private static async Task<string?> SetUpAsync(PendingKeyBrowser browser, string? setupCode, string? appCode = null)
    {
        var (key, token) = await browser.OpenSetupPageAsync();
        var form = new Dictionary<string, string> { ["Code"] = appCode ?? Totp(key), ["Setup"] = "0", ["__RequestVerificationToken"] = token };
        if (setupCode is not null)
        {
            form["SetupCode"] = setupCode;
        }

        return (await browser.SendAsync(HttpMethod.Post, "/api/account/setup-2fa", new FormUrlEncodedContent(form))).Headers.Location?.OriginalString;
    }

    private static async Task AssertSetupPageClosedAsync(PendingKeyBrowser browser)
    {
        var response = await browser.SendAsync(HttpMethod.Get, "/account/setup-2fa");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.EndsWith("/account/login", response.Headers.Location?.OriginalString, StringComparison.Ordinal);
    }

    private async Task<bool> HasKeyAsync(Guid userId)
    {
        await using var db = fixture.Database.DbFactory.CreateSystem();
        return await db.UserTokens.AnyAsync(t => t.UserId == userId && t.Name == "AuthenticatorKey");
    }

    private static string NewPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aA1";

    /// <summary>RFC 6238 (SHA-1, 30 s, 6 digits) on the base32 key, as an authenticator app computes it.</summary>
    internal static string Totp(string base32Key)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bits = string.Concat(base32Key.TrimEnd('=').ToUpperInvariant().Select(c => Convert.ToString(alphabet.IndexOf(c), 2).PadLeft(5, '0')));
        var key = Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2)).ToArray();
        var counter = BitConverter.GetBytes(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(counter);
        }

        var hash = HMACSHA1.HashData(key, counter);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }
}
