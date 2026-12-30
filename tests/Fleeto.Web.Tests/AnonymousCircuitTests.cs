using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Components;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;
/// <summary>The real Blazor hub behind the sign-in and two-factor middleware of web.</summary>
public sealed class AnonymousCircuitFixture : WebFixtureBase
{
    private WebApplication? _app;

    public AnonymousCircuitFixture() : base("web_anonymous_circuit")
    {
    }

    protected override async Task<IServiceProvider> BuildServicesAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        AddServices(builder.Services);
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
        new IdentityBuilder(typeof(ApplicationUser), typeof(ApplicationRole), builder.Services).AddSignInManager();
        builder.Services.AddAuthorizationBuilder().AddFleetoPolicies();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();

        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseMiddleware<TwoFactorEnforcementMiddleware>();
        _app.UseAntiforgery();
        _app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        _app.MapPost("/test/signin/{userId:guid}", async (Guid userId, SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users) =>
        {
            await signIn.SignInWithClaimsAsync((await users.FindByIdAsync(userId.ToString()))!, isPersistent: false, [new Claim("amr", "mfa")]);
            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();
        await _app.StartAsync();
        return _app.Services;
    }

    public HttpClient NewClient()
    {
        var client = _app!.GetTestClient();
        client.BaseAddress = new Uri("https://rmm.test.example/");
        return client;
    }

    public override async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        await Database.DisposeAsync();
    }
}

/// <summary>
/// Somebody who is not signed in gets no Blazor circuit: each one keeps memory on the server for as long as the caller likes.
/// </summary>
public sealed class AnonymousCircuitTests : IClassFixture<AnonymousCircuitFixture>
{
    private readonly AnonymousCircuitFixture _fixture;

    public AnonymousCircuitTests(AnonymousCircuitFixture fixture) => _fixture = fixture;

    private static Task<HttpResponseMessage> NegotiateAsync(HttpClient client) => client.PostAsync("/_blazor/negotiate?negotiateVersion=1", null);

    [Fact]
    public async Task Only_a_signed_in_user_opens_a_connection_to_the_hub()
    {
        using var client = _fixture.NewClient();
        using (var anonymous = await NegotiateAsync(client))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.DoesNotContain("connectionToken", await anonymous.Content.ReadAsStringAsync());
        }

        var user = await _fixture.Database.CreateUserAsync(FleetoRoles.Technician);
        using var signedIn = await client.PostAsync($"/test/signin/{user.Id}", null);
        client.DefaultRequestHeaders.Add("Cookie", signedIn.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        using var allowed = await NegotiateAsync(client);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("connectionToken", await allowed.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Every_page_without_a_sign_in_is_static()
    {
        var anonymous = typeof(App).Assembly.GetTypes()
            .Where(t => t.IsDefined(typeof(RouteAttribute), false) && t.IsDefined(typeof(AllowAnonymousAttribute), false)).ToList();
        Assert.NotEmpty(anonymous);
        Assert.Empty(anonymous.Where(t => !t.IsDefined(typeof(ExcludeFromInteractiveRoutingAttribute), false)).Select(t => t.Name));
    }
}
