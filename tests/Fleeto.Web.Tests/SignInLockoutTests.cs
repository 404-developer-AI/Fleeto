using System.Net;
using System.Security.Claims;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Services;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// The lockout of an account (5 wrong attempts, 15 minutes): attempts that arrive together are counted one by one, a lockout stops new
/// sign-ins and nothing else, an admin ends it, and neither the answer nor the work behind it tells which accounts exist.
/// </summary>
[Collection(AccountHostCollection.Name)]
public sealed class SignInLockoutTests
{
    private const string WrongPassword = "definitely not the password";
    private const string RealPassword = "the real long password of the user";
    private const string Invalid = "/account/login?error=invalid";
    private readonly AccountHostFixture _fixture;

    public SignInLockoutTests(AccountHostFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Wrong_passwords_sent_together_lock_the_account()
    {
        var user = await UserAsync();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => AnonymousLoginAsync(user.Email!, WrongPassword))));

        Assert.True(await LockoutEndAsync(user.Id) > DateTimeOffset.UtcNow);
        Assert.Equal(Invalid, await AnonymousLoginAsync(user.Email!, RealPassword));
        Assert.Equal(0, _fixture.Services.GetRequiredService<SignInGate>().Count);
    }

    [Fact]
    public async Task Wrong_codes_sent_together_lock_the_account_after_five()
    {
        var user = await UserAsync();
        await using (var scope = _fixture.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await AccountService.GetOrCreateAuthenticatorKeyAsync(users, scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>(),
                (await users.FindByIdAsync(user.Id.ToString()))!);
        }

        var cookies = new List<string>();
        Assert.Equal("/account/two-factor", await AnonymousLoginAsync(user.Email!, RealPassword, cookies));
        // No more at once than may wait, so every answer comes from a look at the account.
        var answers = await Task.WhenAll(Enumerable.Range(0, SignInGate.MaxPerAccount).Select(i => Task.Run(() => PostCodeAsync(cookies, $"abc{i}"))));

        Assert.Equal(4, answers.Count(a => a == "/account/two-factor?error=invalid"));
        Assert.Equal(SignInGate.MaxPerAccount - 4, answers.Count(a => a == "/account/login?error=lockedout"));
        Assert.True(await LockoutEndAsync(user.Id) > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task A_lockout_by_somebody_else_leaves_the_session_of_the_user_alone_and_an_admin_ends_it()
    {
        var user = await UserAsync();
        var circuit = await SessionPrincipalAsync(user.Id);
        for (var i = 0; i < 5; i++)
        {
            await AnonymousLoginAsync(user.Email!, WrongPassword);
        }

        Assert.True(await LockoutEndAsync(user.Id) > DateTimeOffset.UtcNow);
        // Identity locks by the clock of the machine and the session is judged by the clock of the test, so the lockout counts for both.
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var until = _fixture.Database.Time.GetUtcNow().AddDays(1);
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, until));
        }

        Assert.NotNull(await Current(circuit).TryGetAsync());
        Assert.True(await SignerAllowsAsync(user.Id, Permissions.RemoteControl));
        Assert.Equal(Invalid, await AnonymousLoginAsync(user.Email!, RealPassword));

        const string newPassword = "a fresh long password set by an admin";
        var reset = await _fixture.Services.GetRequiredService<UserAdminService>().SetPasswordAsync(WebFixtureBase.Admin(), user.Id, newPassword);
        Assert.True(reset.Success, reset.Problem);
        Assert.Null(await LockoutEndAsync(user.Id));
        Assert.Equal("/account/two-factor", await AnonymousLoginAsync(user.Email!, newPassword));
        // The session from before the new password still ends, by its security stamp.
        Assert.Null(await Current(circuit).TryGetAsync());
    }

    [Fact]
    public async Task Every_address_gets_the_same_answer_for_as_much_work()
    {
        var known = await UserAsync();
        var linked = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Users.Where(u => u.Id == linked.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraObjectId, Guid.NewGuid()));
        }

        var withoutPassword = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        string[] addresses = [known.Email!, linked.Email!, withoutPassword.Email!, $"nobody-{Guid.NewGuid():N}@test.example"];
        // Past the fifth attempt, so the known account is also seen while it is locked.
        for (var i = 0; i < 7; i++)
        {
            foreach (var address in addresses)
            {
                var before = _fixture.Hasher.Verified;
                Assert.Equal(Invalid, await AnonymousLoginAsync(address, WrongPassword));
                Assert.Equal(1, _fixture.Hasher.Verified - before);
            }
        }
    }

    [Fact]
    public async Task Attempts_that_arrive_together_wait_for_each_other_on_every_address()
    {
        var known = await UserAsync();
        var linked = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.Users.Where(u => u.Id == linked.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraObjectId, Guid.NewGuid()));
        }

        var unknown = $"nobody-{Guid.NewGuid():N}@test.example";
        foreach (var address in new[] { known.Email!, linked.Email!, unknown })
        {
            _fixture.Hasher.TakePeak();
            // Another spelling of the address is the same address.
            var answers = await Task.WhenAll(Enumerable.Range(0, SignInGate.MaxPerAccount)
                .Select(i => Task.Run(() => AnonymousLoginAsync(i % 2 == 0 ? address : address.ToUpperInvariant(), WrongPassword))));
            Assert.All(answers, a => Assert.Equal(Invalid, a));
            Assert.Equal(1, _fixture.Hasher.TakePeak());
        }

        Assert.Equal(0, _fixture.Services.GetRequiredService<SignInGate>().Count);
    }

    private async Task<ApplicationUser> UserAsync()
    {
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        await SetPasswordAsync(user.Id, RealPassword);
        return user;
    }

    private async Task<string?> AnonymousLoginAsync(string email, string password, List<string>? twoFactorCookies = null)
    {
        var (afCookie, afToken) = AnonymousAntiforgery();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/account/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = email, ["Password"] = password, ["__RequestVerificationToken"] = afToken
            })
        };
        request.Headers.Add("Cookie", $"{StaleSessionTests.AntiforgeryCookie}={afCookie}");
        var response = await _fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        twoFactorCookies?.AddRange(response.Headers.GetValues("Set-Cookie").Select(v => v.Split(';')[0]));
        return response.Headers.Location?.OriginalString;
    }

    private async Task<string?> PostCodeAsync(IEnumerable<string> twoFactorCookies, string code)
    {
        var (afCookie, afToken) = AnonymousAntiforgery();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/account/two-factor")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["Code"] = code, ["__RequestVerificationToken"] = afToken })
        };
        request.Headers.Add("Cookie", string.Join("; ", twoFactorCookies.Prepend($"{StaleSessionTests.AntiforgeryCookie}={afCookie}")));
        return (await _fixture.Client.SendAsync(request)).Headers.Location?.OriginalString;
    }

    /// <summary>An antiforgery cookie and request token for an anonymous visitor, as the sign-in page hands out.</summary>
    private (string Cookie, string Token) AnonymousAntiforgery()
    {
        using var scope = _fixture.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost");
        var tokens = scope.ServiceProvider.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        var setCookie = context.Response.Headers.SetCookie.ToString();
        var prefix = StaleSessionTests.AntiforgeryCookie + "=";
        var value = setCookie[(setCookie.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)..].Split(';')[0];
        return (value, tokens.RequestToken!);
    }

    private async Task SetPasswordAsync(Guid userId, string password)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await users.AddPasswordAsync((await users.FindByIdAsync(userId.ToString()))!, password);
        Assert.True(result.Succeeded);
    }

    private async Task<ClaimsPrincipal> SessionPrincipalAsync(Guid userId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync();
        var identity = new ClaimsIdentity("test");
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
        identity.AddClaim(new Claim(TwoFactorGate.SecurityStampClaimType, stamp!));
        return new ClaimsPrincipal(identity);
    }

    private async Task<DateTimeOffset?> LockoutEndAsync(Guid userId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.LockoutEnd).SingleAsync();
    }

    private async Task<bool> SignerAllowsAsync(Guid userId, string permission)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await ScriptCheckResolver.UserHasPermissionAsync(db, userId, permission, CancellationToken.None);
    }

    private CurrentUser Current(ClaimsPrincipal principal) =>
        new(new FixedAuthenticationState(principal), _fixture.Database.DbFactory, new HttpContextAccessor(), _fixture.Database.Time);

    private sealed class FixedAuthenticationState : Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider
    {
        private readonly ClaimsPrincipal _principal;

        public FixedAuthenticationState(ClaimsPrincipal principal) => _principal = principal;

        public override Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(_principal));
    }
}
