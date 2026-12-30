using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Security;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Two-factor secrets at rest: the authenticator key is stored encrypted and bound to its user, recovery codes are stored
/// only as hashes and each redeems once.
/// </summary>
[Collection(WebCollection.Name)]
public class TwoFactorStoreTests
{
    private readonly WebFixture _fixture;

    public TwoFactorStoreTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<ApplicationUser> CreateUserAsync(UserManager<ApplicationUser> users)
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = email, Email = email, DisplayName = "User", CreatedAt = DateTime.UtcNow };
        var result = await users.CreateAsync(user, "correct horse battery staple");
        Assert.True(result.Succeeded, string.Join(" ", result.Errors.Select(e => e.Description)));
        return user;
    }

    [Fact]
    public async Task Authenticator_key_is_stored_encrypted_and_round_trips()
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await CreateUserAsync(users);

        await users.ResetAuthenticatorKeyAsync(user);
        var key = await users.GetAuthenticatorKeyAsync(user);
        Assert.False(string.IsNullOrEmpty(key));

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var stored = await db.UserTokens.AsNoTracking()
            .Where(t => t.UserId == user.Id && t.Name == "AuthenticatorKey")
            .Select(t => t.Value)
            .SingleAsync();
        Assert.NotNull(stored);
        Assert.DoesNotContain(key!, stored);

        // Bound to the user: the ciphertext does not decrypt for another account.
        var secrets = _fixture.Services.GetRequiredService<SecondFactorSecrets>();
        Assert.Equal(key, secrets.Open(SecondFactorSecrets.AuthenticatorKeyName, user.Id, stored!));
        Assert.ThrowsAny<Exception>(() => secrets.Open(SecondFactorSecrets.AuthenticatorKeyName, Guid.NewGuid(), stored!));

        // A fresh scope (new context) reads the same key back.
        await using var second = _fixture.Services.CreateAsyncScope();
        var users2 = second.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var reloaded = await users2.FindByIdAsync(user.Id.ToString());
        Assert.Equal(key, await users2.GetAuthenticatorKeyAsync(reloaded!));
    }

    /// <summary>
    /// The workers hold the root key and can read a backup, so after the period for a rollback nothing that proves a second factor opens
    /// with it, equal recovery codes of two users are stored differently, and what users have keeps working.
    /// </summary>
    [Fact]
    public async Task Secrets_of_an_earlier_release_are_sealed_with_the_key_of_web_a_day_after_the_update()
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        async Task<(string Key, string Codes)> StoredAsync(ApplicationUser of) =>
            ((await db.UserTokens.AsNoTracking().SingleAsync(t => t.UserId == of.Id && t.Name == "AuthenticatorKey")).Value!,
                (await db.UserTokens.AsNoTracking().SingleAsync(t => t.UserId == of.Id && t.Name == "RecoveryCodes")).Value!);

        // Its own secrets: those of the fixture may have been switched by another test.
        var key = new WebKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var secrets = new SecondFactorSecrets(key, _fixture.Database.SecretProtector);
        var store = new FleetoUserStore(db, secrets);
        var (one, two) = (await CreateUserAsync(users), await CreateUserAsync(users));
        await db.UserTokens.ExecuteDeleteAsync();
        foreach (var user in new[] { one, two })
        {
            await store.SetAuthenticatorKeyAsync(user, "SEED" + user.Id.ToString("N"), CancellationToken.None);
            await store.ReplaceCodesAsync(user, ["AAAAA-BBBBB", "CCCCC-DDDDD"], CancellationToken.None);
        }

        await db.SaveChangesAsync();
        var before = await StoredAsync(one);
        Assert.Equal("SEED" + one.Id.ToString("N"), _fixture.Database.SecretProtector.Unprotect(SecretPurposes.Identity, before.Key, "AuthenticatorKey|" + one.Id));

        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(_fixture.Database.Time.GetUtcNow());
        var settings = new Infrastructure.Settings.SettingsStore(_fixture.Database.DbFactory, _fixture.Database.SecretProtector, time);
        await db.Settings.Where(s => s.Key == Infrastructure.Settings.SettingKeys.WebKeySince).ExecuteDeleteAsync();
        SecondFactorSealing Sealing(SecondFactorSecrets with) => new(_fixture.Database.DbFactory, settings, with, time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SecondFactorSealing>.Instance);

        Assert.False(await Sealing(secrets).SealAsync(CancellationToken.None));
        time.Advance(SecondFactorSecrets.RollbackPeriod - TimeSpan.FromMinutes(1));
        Assert.False(await Sealing(secrets).SealAsync(CancellationToken.None));
        Assert.Equal(before, await StoredAsync(one));

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await Sealing(secrets).SealAsync(CancellationToken.None));
        var (first, second) = (await StoredAsync(one), await StoredAsync(two));
        Assert.All(new[] { first.Key, first.Codes, second.Key, second.Codes }, v => Assert.True(WebKey.IsSealed(v)));
        Assert.NotEqual(first.Codes, second.Codes);

        db.ChangeTracker.Clear();
        Assert.Equal("SEED" + one.Id.ToString("N"), await store.GetAuthenticatorKeyAsync(one, CancellationToken.None));
        Assert.True(await store.RedeemCodeAsync(one, "aaaaabbbbb", CancellationToken.None));
        Assert.False(await store.RedeemCodeAsync(one, "AAAAA-BBBBB", CancellationToken.None));
        Assert.Equal(1, await store.CountCodesAsync(one, CancellationToken.None));

        // A start after that seals from the first moment, without waiting again.
        var restarted = new SecondFactorSecrets(key, _fixture.Database.SecretProtector);
        Assert.True(await Sealing(restarted).SealAsync(CancellationToken.None));
        Assert.True(restarted.IsSealing);
        await db.UserTokens.ExecuteDeleteAsync();
    }

    /// <summary>
    /// The start of the period for a rollback is written once. A value nobody can use never starts the period again, because that would keep
    /// the secrets readable with the root key.
    /// </summary>
    [Theory]
    [InlineData("not a time", true)]
    [InlineData("", true)]
    [InlineData("+1.00:00:00", true)]
    [InlineData("+00:02:00", false)]
    public async Task A_start_with_the_key_of_web_that_cannot_be_right_never_starts_the_period_again(string since, bool sealsNow)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await using var scope = _fixture.Services.CreateAsyncScope();
        var user = await CreateUserAsync(scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        await db.UserTokens.ExecuteDeleteAsync();
        var secrets = new SecondFactorSecrets(new WebKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), _fixture.Database.SecretProtector);
        await new FleetoUserStore(db, secrets).SetAuthenticatorKeyAsync(user, "SEED", CancellationToken.None);
        await db.SaveChangesAsync();

        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(_fixture.Database.Time.GetUtcNow());
        var settings = new Infrastructure.Settings.SettingsStore(_fixture.Database.DbFactory, _fixture.Database.SecretProtector, time);
        var value = since.StartsWith('+')
            ? time.GetUtcNow().UtcDateTime.Add(TimeSpan.Parse(since[1..], System.Globalization.CultureInfo.InvariantCulture)).ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            : since;
        await settings.SetStringAsync(Infrastructure.Settings.SettingKeys.WebKeySince, value, encrypted: false, null);

        var sealing = new SecondFactorSealing(_fixture.Database.DbFactory, settings, secrets, time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SecondFactorSealing>.Instance);
        Assert.Equal(sealsNow, await sealing.SealAsync(CancellationToken.None));

        Assert.Equal(value, await settings.GetStringAsync(Infrastructure.Settings.SettingKeys.WebKeySince));
        Assert.Equal(sealsNow, WebKey.IsSealed((await db.UserTokens.AsNoTracking().SingleAsync(t => t.UserId == user.Id && t.Name == "AuthenticatorKey")).Value!));
        await db.UserTokens.ExecuteDeleteAsync();
        await db.Settings.Where(s => s.Key == Infrastructure.Settings.SettingKeys.WebKeySince).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task Recovery_codes_are_stored_hashed_and_redeem_once()
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await CreateUserAsync(users);

        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.ToList();
        Assert.Equal(10, codes.Count);

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var stored = await db.UserTokens.AsNoTracking()
                .Where(t => t.UserId == user.Id && t.Name == "RecoveryCodes")
                .Select(t => t.Value)
                .SingleAsync();
            foreach (var code in codes)
            {
                Assert.DoesNotContain(code, stored!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(code.Replace("-", string.Empty), stored!, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Equal(10, await users.CountRecoveryCodesAsync(user));
        Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[3])).Succeeded);
        Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[3])).Succeeded);
        Assert.Equal(9, await users.CountRecoveryCodesAsync(user));

        // Typed without the hyphen and in lower case still works, once.
        Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[5].Replace("-", string.Empty).ToLowerInvariant())).Succeeded);
        Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(user, "not-a-code")).Succeeded);
        Assert.Equal(8, await users.CountRecoveryCodesAsync(user));
    }
}
