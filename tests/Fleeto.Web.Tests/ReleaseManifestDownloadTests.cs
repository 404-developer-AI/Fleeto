using System.Net;
using Fleeto.Infrastructure.Data;
using Fleeto.Web.Account;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;

/// <summary>Web serves the release manifest and its install signature to an install command without a sign-in, byte for byte.</summary>
public sealed class ReleaseManifestDownloadTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("fleeto-release-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public async Task The_manifest_and_its_signature_are_served_without_a_sign_in_and_nothing_else_of_the_folder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["Release:Directory"] = _directory;
        builder.Configuration["Agent:BinariesDirectory"] = _directory;
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
        builder.Services.AddAuthorizationBuilder().AddFleetoPolicies();
        // Only the health endpoint asks for it, and no request here goes there.
        builder.Services.AddSingleton<IFleetoDbContextFactory>(_ => throw new InvalidOperationException("No database in this test."));
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter(AccountEndpoints.DownloadRateLimitPolicy, o => (o.PermitLimit, o.Window) = (1, TimeSpan.FromHours(1)));
            options.AddFixedWindowLimiter(AccountEndpoints.ManifestRateLimitPolicy, o => (o.PermitLimit, o.Window) = (5, TimeSpan.FromHours(1)));
        });
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapOperationalEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using (var missing = await client.GetAsync("/agent/download/manifest.json"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        var manifest = "{\r\n  \"formatVersion\": 1\n}\n"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_directory, "manifest.json"), manifest);
        await File.WriteAllTextAsync(Path.Combine(_directory, "manifest.json.installsig"), "c2ln\n");
        await File.WriteAllTextAsync(Path.Combine(_directory, "manifest.json.sig"), "other");
        Assert.Equal(manifest, await client.GetByteArrayAsync("/agent/download/manifest.json"));
        Assert.Equal("c2ln\n", await client.GetStringAsync("/agent/download/manifest.json.installsig"));
        using (var other = await client.GetAsync("/agent/download/manifest.json.sig"))
        {
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        }

        // Rate limited, apart from the downloads of the agent.
        Assert.Equal(manifest, await client.GetByteArrayAsync("/agent/download/manifest.json"));
        Assert.Equal(manifest, await client.GetByteArrayAsync("/agent/download/manifest.json"));
        using var limited = await client.GetAsync("/agent/download/manifest.json");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }
}
