using System.Security.Claims;
using Bunit;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Performance;
using Fleeto.Web.Components.Shared;
using Fleeto.Web.Performance;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Fleeto.Web.Tests;

/// <summary>A page that stays open reads with the rights the user has now, not with those it had when the page opened (0.9.1).</summary>
[Collection(WebCollection.Name)]
public sealed class PageCallerTests
{
    private readonly WebFixture _fixture;

    public PageCallerTests(WebFixture fixture) => _fixture = fixture;

    public sealed class ReadingPage : FleetoPageBase
    {
        public Task<bool> ReadsAlertsAsync()
        {
            var may = false;
            return ReadAsync();

            async Task<bool> ReadAsync()
            {
                await LoadAsync(caller =>
                {
                    may = caller.Has(Permissions.AlertsView);
                    return Task.CompletedTask;
                });
                return may;
            }
        }
    }

    [Fact]
    public async Task An_open_page_reads_with_the_rights_of_this_moment()
    {
        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        string stamp;
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            stamp = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).SecurityStamp!;
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(TwoFactorGate.SecurityStampClaimType, stamp), new Claim("amr", "mfa")], "test"));
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Services.AddLogging();
        context.Services.AddSingleton<TimeProvider>(_fixture.Database.Time);
        context.Services.AddSingleton(new CurrentUser(new FixedState(principal), _fixture.Database.DbFactory, new HttpContextAccessor(), _fixture.Database.Time));
        context.Services.AddScoped<TimeDisplay>();
        context.Services.AddSingleton(new PerfRecorder("web", _fixture.Services.GetRequiredService<PerfSettingsCache>(), _fixture.Database.Time));
        context.Services.AddSingleton<PageRoutes>();
        var page = context.Render<ReadingPage>().Instance;
        Assert.True(await page.ReadsAlertsAsync());

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.UserRoles.Where(r => r.UserId == user.Id).ExecuteDeleteAsync();
        }

        _fixture.Database.Time.Advance(TimeSpan.FromSeconds(6));
        Assert.False(await page.ReadsAlertsAsync());
    }

    private sealed class FixedState(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(principal));
    }
}
