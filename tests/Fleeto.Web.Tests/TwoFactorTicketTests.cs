using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Settings;
using Fleeto.Web.Account;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;

/// <summary>
/// A test server with AddIdentity, the cookies and the stamp validation of Program and the real sign-in endpoints. Test only: an
/// antiforgery token as the sign-in page hands out, and a "who am I" that needs completed two-factor authentication.
/// </summary>
public sealed class TwoFactorTicketFixture : WebFixtureBase
{
    private WebApplication? _app;

    public TwoFactorTicketFixture() : base("web_2fa_ticket")
    {
    }

    protected override async Task<IServiceProvider> BuildServicesAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        AddServices(builder.Services);

        // As Program.
        builder.Services.AddIdentity<ApplicationUser, ApplicationRole>(WebServiceRegistration.ConfigureIdentity).AddFleetoIdentityStores();
        builder.Services.Configure<SecurityStampValidatorOptions>(options =>
        {
            options.ValidationInterval = TimeSpan.FromMinutes(5);
            options.OnRefreshingPrincipal = context =>
            {
                TwoFactorGate.CarryOverSecondFactor(context.CurrentPrincipal, context.NewPrincipal);
                return Task.CompletedTask;
            };
        });
        builder.Services.ConfigureApplicationCookie(options =>
        {
            options.LoginPath = "/account/login";
            options.ExpireTimeSpan = TimeSpan.FromHours(12);
            options.SlidingExpiration = true;
            options.Cookie.Name = "__Host-fleeto-auth";
        });
        builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme,
            WebServiceRegistration.ConfigureTwoFactorTicketCookie);
        builder.Services.AddAntiforgery(options =>
        {
            options.Cookie.Name = "__Host-fleeto-af";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
        });
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options =>
            options.AddPolicy(AccountEndpoints.AuthRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));

        _app = builder.Build();
        _app.UseRouting();
        _app.UseRateLimiter();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseMiddleware<TwoFactorEnforcementMiddleware>();
        _app.UseAntiforgery();
        _app.MapAccountEndpoints();
        _app.MapEntraSignInEndpoints();
        _app.MapGet("/test/antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!)).AllowAnonymous();
        _app.MapGet("/test/whoami", (HttpContext context) => Results.Text(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!))
            .RequireAuthorization().RequireCompletedTwoFactor();
        await _app.StartAsync();
        return _app.Services;
    }

    public TwoFactorTicketBrowser NewBrowser() => new(_app!.GetTestServer().CreateHandler());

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
public sealed class TwoFactorTicketBrowser(HttpMessageHandler handler) : IDisposable
{
    public const string TicketCookie = "__Host-fleeto-2fa";
    private readonly HttpClient _client = new(handler) { BaseAddress = new Uri("https://localhost/") };
    private readonly Dictionary<string, string> _cookies = [];

    public string? Ticket => _cookies.GetValueOrDefault(TicketCookie);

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

    public async Task<string?> PostAsync(string path, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = await (await SendAsync(HttpMethod.Get, "/test/antiforgery")).Content.ReadAsStringAsync();
        return (await SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(form))).Headers.Location?.OriginalString;
    }

    public Task<string?> PasswordAsync(string email, string password) =>
        PostAsync("/api/account/login", new() { ["Email"] = email, ["Password"] = password });

    public Task<string?> CodeAsync(string code) => PostAsync("/api/account/two-factor", new() { ["Code"] = code });

    public async Task<string?> WhoAmIAsync()
    {
        var response = await SendAsync(HttpMethod.Get, "/test/whoami");
        return response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadAsStringAsync() : null;
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// The ticket between the first and the second factor ends when the first factor is withdrawn, like a completed session, and never
/// lives longer than its five minutes.
/// </summary>
public sealed class TwoFactorTicketTests(TwoFactorTicketFixture fixture) : IClassFixture<TwoFactorTicketFixture>
{
    private const string TenantId = "11111111-2222-3333-4444-555555555555";
    private const string Expired = "/account/login?error=twofactorexpired";

    public enum Withdrawal
    {
        NewPassword,
        Link,
        Unlink
    }

    [Theory]
    [InlineData(Withdrawal.NewPassword)]
    [InlineData(Withdrawal.Link)]
    [InlineData(Withdrawal.Unlink)]
    public async Task A_ticket_from_before_the_first_factor_was_withdrawn_is_refused(Withdrawal withdrawal)
    {
        var user = await NewUserAsync();
        var objectId = Guid.NewGuid();
        if (withdrawal == Withdrawal.Unlink)
        {
            await EnableEntraAsync();
            await SucceedsAsync(Users.LinkEntraAsync(WebFixtureBase.Admin(), user.Id, objectId.ToString(), "user@test.example"));
        }

        // The first factor is right; the browser now waits for the code. A second session, completed before the change, is the control.
        using var waiting = fixture.NewBrowser();
        using var completed = fixture.NewBrowser();
        foreach (var browser in new[] { waiting, completed })
        {
            Assert.Equal("/account/two-factor", withdrawal == Withdrawal.Unlink
                ? await EntraSignInAsync(browser, objectId)
                : await browser.PasswordAsync(user.Email, user.Password));
        }

        Assert.Equal("/", await completed.CodeAsync(Totp(user.Key)));
        Assert.Equal(user.Id.ToString(), await completed.WhoAmIAsync());

        await SucceedsAsync(withdrawal switch
        {
            Withdrawal.NewPassword => Users.SetPasswordAsync(WebFixtureBase.Admin(), user.Id, NewPassword()),
            Withdrawal.Link => Users.LinkEntraAsync(WebFixtureBase.Admin(), user.Id, objectId.ToString(), "user@test.example"),
            _ => Users.UnlinkEntraAsync(WebFixtureBase.Admin(), user.Id)
        });

        // Control: the change ends the completed session at once, and the withdrawn first factor starts no new sign-in.
        Assert.Null(await completed.WhoAmIAsync());
        using var fresh = fixture.NewBrowser();
        Assert.StartsWith("/account/login?error=", withdrawal == Withdrawal.Unlink
            ? await EntraSignInAsync(fresh, objectId)
            : await fresh.PasswordAsync(user.Email, user.Password), StringComparison.Ordinal);

        // The ticket from before the change is worthless as well, also with the right code, and is gone from the browser.
        Assert.Equal(Expired, await waiting.CodeAsync(Totp(user.Key)));
        Assert.Null(await waiting.WhoAmIAsync());
        Assert.Null(waiting.Ticket);
    }

    [Fact]
    public async Task Answering_with_codes_does_not_lengthen_the_five_minutes_of_a_ticket()
    {
        var user = await NewUserAsync();
        using var inTime = fixture.NewBrowser();
        using var tooLate = fixture.NewBrowser();
        foreach (var browser in new[] { inTime, tooLate })
        {
            Assert.Equal("/account/two-factor", await browser.PasswordAsync(user.Email, user.Password));
        }

        // Past half the lifetime, where a sliding cookie would be renewed. A wrong code leaves the ticket usable.
        fixture.Database.Time.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal("/account/two-factor?error=invalid", await tooLate.CodeAsync(string.Empty));
        Assert.Equal("/account/two-factor?error=invalid", await inTime.CodeAsync("abcdef"));
        Assert.Equal("/", await inTime.CodeAsync(Totp(user.Key)));
        Assert.Equal(user.Id.ToString(), await inTime.WhoAmIAsync());

        fixture.Database.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(Expired, await tooLate.CodeAsync(Totp(user.Key)));
        Assert.Null(await tooLate.WhoAmIAsync());
    }

    private UserAdminService Users => fixture.Services.GetRequiredService<UserAdminService>();

    private static async Task SucceedsAsync(Task<ServiceResult> change)
    {
        var result = await change;
        Assert.True(result.Success, result.Problem);
    }

    /// <summary>A technician with a password and an enrolled authenticator.</summary>
    private async Task<(Guid Id, string Email, string Password, string Key)> NewUserAsync()
    {
        var email = $"ticket-{Guid.NewGuid():N}@test.example";
        var password = NewPassword();
        var created = await Users.CreateAsync(WebFixtureBase.Admin(), email, "Ticket user", password, [FleetoRoles.Technician]);
        Assert.True(created.Success, created.Problem);
        await using var scope = fixture.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(created.Value.ToString()))!;
        Assert.True((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.True((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        return (user.Id, email, password, (await users.GetAuthenticatorKeyAsync(user))!);
    }

    [Fact]
    public async Task Microsoft_stops_handling_the_second_factor_also_for_a_sign_in_that_was_waiting()
    {
        var user = await NewUserAsync();
        var objectId = Guid.NewGuid();
        await EnableEntraAsync(microsoftHandlesSecondFactor: true);
        await SucceedsAsync(Users.LinkEntraAsync(WebFixtureBase.Admin(), user.Id, objectId.ToString(), "user@test.example"));

        using var control = fixture.NewBrowser();
        Assert.Equal("/", await EntraSignInAsync(control, objectId));
        Assert.Equal(user.Id.ToString(), await control.WhoAmIAsync());

        // Switched off while the browser waits for the answer of Microsoft.
        using var waiting = fixture.NewBrowser();
        Assert.Equal("/account/two-factor", await EntraSignInAsync(waiting, objectId, async () =>
            await SucceedsAsync(fixture.Services.GetRequiredService<SignInSettingsService>().SaveAsync(WebFixtureBase.Admin(),
                new SignInInput(true, TenantId, "66666666-7777-8888-9999-000000000000", null, null, MicrosoftHandlesSecondFactor: false), null))));
        Assert.Null(await waiting.WhoAmIAsync());
        Assert.Null(await control.WhoAmIAsync());
    }

    private Task EnableEntraAsync(bool microsoftHandlesSecondFactor = false) =>
        fixture.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.EntraSignIn, new EntraSignInSettings
        {
            Enabled = true,
            TenantId = TenantId,
            ClientId = "66666666-7777-8888-9999-000000000000",
            ClientSecret = "secret-value",
            ClientSecretExpiresAt = fixture.Database.Time.GetUtcNow().UtcDateTime.AddDays(90),
            MicrosoftHandlesSecondFactor = microsoftHandlesSecondFactor
        }, encrypted: true, userId: null);

    /// <summary>
    /// Signs in through the real endpoints with a token that proves one factor; the test takes the place of Microsoft and of the workers.
    /// </summary>
    private async Task<string?> EntraSignInAsync(TwoFactorTicketBrowser browser, Guid objectId, Func<Task>? whileWaiting = null)
    {
        var authorize = await browser.PostAsync("/api/account/entra/start", []);
        var query = QueryHelpers.ParseQuery(new Uri(authorize!).Query);
        var callback = browser.SendAsync(HttpMethod.Get, $"{EntraSignIn.CallbackPath}?code=test-code&state={Uri.EscapeDataString(query["state"]!)}");
        var claims = new SignInClaims(objectId.ToString(), TenantId, "user@test.example", "User", MfaProven: false, query["nonce"]);
        // A slow computer is not a failure, so the limit is wide.
        var answered = false;
        var waiting = Stopwatch.StartNew();
        while (!callback.IsCompleted && waiting.Elapsed < TimeSpan.FromMinutes(1))
        {
            await using var db = fixture.Database.DbFactory.CreateSystem();
            if (await db.SignInExchanges.SingleOrDefaultAsync(e => e.State == SignInExchangeState.Requested) is { } exchange)
            {
                if (whileWaiting is not null)
                {
                    await whileWaiting();
                }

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

    private static string NewPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aA1";

    /// <summary>RFC 6238 (SHA-1, 30 s, 6 digits) on the base32 key, as an authenticator app computes it.</summary>
    private static string Totp(string base32Key)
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
