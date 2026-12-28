using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Testing;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Deployment tokens and approval (0.9.0): a deployment token has no limit on uses and no expiry or one year, and its Intune package reads
/// the token from a file; waiting endpoints are listed, approved and rejected only by users with Approve endpoints and the whole site,
/// approving can switch them to managed, a move stays inside the client, and revoking a token can reject what waits from it.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class DeploymentTokenTests
{
    private const string Fingerprint = "0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly WebFixture _fixture;

    public DeploymentTokenTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private EnrollmentService Enrollment => _fixture.Services.GetRequiredService<EnrollmentService>();

    private PendingEndpointService Pending => _fixture.Services.GetRequiredService<PendingEndpointService>();

    private async Task<Endpoint> PendingAsync(Site site, string hostname, Guid? tokenId = null)
    {
        var endpoint = await _fixture.Database.CreateEndpointAsync(site, EndpointTier.AgentOnly, hostname);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.ApprovalState, EndpointApprovalState.Pending)
            .SetProperty(e => e.EnrolledWithTokenId, tokenId));
        return endpoint;
    }

    [Fact]
    public void The_intune_package_reads_the_token_from_a_file_and_picks_the_architecture_of_windows()
    {
        var package = InstallCommand.BuildDeploymentPackage("https://rmm.example.com/", "agents.rmm.example.com", 443, Fingerprint, null);

        Assert.Contains("--token-file (Join-Path $PSScriptRoot 'token.txt')", package.InstallScript);
        Assert.DoesNotContain("--token '", package.InstallScript);
        Assert.Contains("--server 'agents.rmm.example.com:443'", package.InstallScript);
        Assert.Contains($"--ca-fingerprint '{Fingerprint.ToLowerInvariant()}'", package.InstallScript);
        Assert.Contains("PROCESSOR_ARCHITEW6432", package.InstallScript);
        Assert.Contains("$u = 'https://rmm.example.com/agent/download/'", package.InstallScript);
        Assert.Contains("exit $code", package.InstallScript);
        EnrollmentTests.AssertStagesInAFolderOfAdministrators(package.InstallScript);
        Assert.Equal(@"C:\Program Files\Fleeto\Agent\fleeto-agent.exe", package.DetectionPath);
        Assert.Contains("-File install.ps1", package.InstallCommand);

        Assert.Throws<ArgumentException>(() => InstallCommand.BuildDeploymentPackage("https://rmm.example.com", "agents'; calc", 443, Fingerprint, null));
    }

    [Fact]
    public async Task A_deployment_token_has_no_limit_on_uses_and_no_expiry_or_one_year()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var technician = WebFixtureBase.Technician();

        var forever = await Enrollment.CreateDeploymentAsync(technician, site.Id, "Intune Autopilot", expiresInOneYear: false, maxPending: 40);
        var yearly = await Enrollment.CreateDeploymentAsync(technician, site.Id, "Intune yearly", expiresInOneYear: true, maxPending: 25);

        Assert.True(forever.Success, forever.Problem);
        Assert.True(yearly.Success, yearly.Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var rows = await db.EnrollmentTokens.AsNoTracking().Where(t => t.SiteId == site.Id).ToListAsync();
        var foreverRow = rows.Single(t => t.Id == forever.Value!.Id);
        Assert.Equal(EnrollmentTokenKind.Deployment, foreverRow.Kind);
        Assert.Null(foreverRow.ExpiresAt);
        Assert.Null(foreverRow.MaxUses);
        Assert.Equal(40, foreverRow.MaxPending);
        var yearlyRow = rows.Single(t => t.Id == yearly.Value!.Id);
        // PostgreSQL keeps microseconds.
        var expected = _fixture.Database.Time.GetUtcNow().UtcDateTime + EndpointApprovalRules.DeploymentLifetime;
        Assert.True(Math.Abs((yearlyRow.ExpiresAt!.Value - expected).TotalMilliseconds) < 1, $"{yearlyRow.ExpiresAt:O} is not {expected:O}");

        // The package never holds the token; the token is shown once on its own.
        if (forever.Value!.Deployment is { } package)
        {
            Assert.DoesNotContain(forever.Value.Token, package.InstallScript, StringComparison.Ordinal);
        }

        var audit = await db.AuditEntries.AsNoTracking()
            .SingleAsync(a => a.Action == AuditActions.EnrollmentTokenCreated && a.TargetId == foreverRow.Id.ToString());
        Assert.Contains("Deployment", audit.DetailsJson, StringComparison.Ordinal);
        Assert.DoesNotContain(forever.Value.Token, audit.DetailsJson ?? string.Empty, StringComparison.Ordinal);

        var listed = await Enrollment.ListAsync(technician, site.Id);
        Assert.Contains(listed, t => t.Id == foreverRow.Id && t.Kind == EnrollmentTokenKind.Deployment && t.ExpiresAt is null && t.Status == "Active");

        Assert.False((await Enrollment.CreateDeploymentAsync(technician, site.Id, "Too many", false, 501)).Success);
        Assert.False((await Enrollment.CreateDeploymentAsync(technician, site.Id, "Too few", false, 0)).Success);
        var readOnly = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.Equal(ServiceResult.ForbiddenProblem, (await Enrollment.CreateDeploymentAsync(readOnly, site.Id, "Nope", false, 25)).Problem);
    }

    [Fact]
    public async Task Waiting_endpoints_are_listed_and_approved_only_with_the_permission_and_the_whole_site()
    {
        await _fixture.Database.LoadTestLicenseAsync(1000);
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var otherSite = await _fixture.Database.CreateSiteAsync(client.Id, "Office");
        var waiting = await PendingAsync(site, "WS-WAITING");
        var technician = WebFixtureBase.Technician();

        var rows = await Pending.ListAsync(technician, client.Id);
        var row = Assert.Single(rows);
        Assert.Equal(waiting.Id, row.Id);
        Assert.Equal(2, row.ClientSites.Count);
        Assert.Equal(1, await Pending.CountAsync(technician, client.Id));

        // Read-only users and users with only part of the site see nothing and approve nothing.
        var readOnly = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.Equal(0, await Pending.CountAsync(readOnly, client.Id));
        Assert.False((await Pending.ApproveAsync(readOnly, [waiting.Id], null, false)).Success);
        var partial = WebFixtureBase.CallerWith(new AccessScope(false, false, [client.Id], [], [], [site.Id], [waiting.Id]), FleetoRoles.Technician);
        Assert.Empty(await Pending.ListAsync(partial, client.Id));
        Assert.Equal(ServiceResult.WholeSiteProblem, (await Pending.ApproveAsync(partial, [waiting.Id], null, false)).Problem);
        Assert.Equal(ServiceResult.WholeSiteProblem, (await Pending.RejectAsync(partial, [waiting.Id])).Problem);

        // A site of another client is refused before anything changes.
        var otherClient = await _fixture.Database.CreateClientAsync();
        var foreignSite = await _fixture.Database.CreateSiteAsync(otherClient.Id);
        Assert.False((await Pending.ApproveAsync(technician, [waiting.Id], foreignSite.Id, false)).Success);

        var approved = await Pending.ApproveAsync(technician, [waiting.Id], otherSite.Id, makeManaged: true);

        Assert.True(approved.Success, approved.Problem);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var endpoint = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == waiting.Id);
        Assert.Equal(EndpointApprovalState.Approved, endpoint.ApprovalState);
        Assert.Equal(otherSite.Id, endpoint.SiteId);
        Assert.Equal(EndpointTier.Managed, endpoint.Tier);
        Assert.Empty(await Pending.ListAsync(technician, client.Id));
    }

    [Fact]
    public async Task Revoking_a_deployment_token_rejects_what_waits_from_it()
    {
        var client = await _fixture.Database.CreateClientAsync();
        var site = await _fixture.Database.CreateSiteAsync(client.Id);
        var (_, token) = await _fixture.Database.CreateDeploymentTokenAsync(site);
        var fromToken = await PendingAsync(site, "WS-LEAKED", token.Id);
        var other = await PendingAsync(site, "WS-OTHER");
        var technician = WebFixtureBase.Technician();

        var result = await Pending.RevokeTokenAndRejectAsync(technician, token.Id);

        Assert.True(result.Success, result.Problem);
        Assert.Equal(1, result.Value);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.NotNull(await db.EnrollmentTokens.Where(t => t.Id == token.Id).Select(t => t.RevokedAt).SingleAsync());
        Assert.False(await db.Endpoints.AnyAsync(e => e.Id == fromToken.Id));
        Assert.True(await db.Endpoints.AnyAsync(e => e.Id == other.Id));
        Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditActions.EndpointRejected && a.TargetId == fromToken.Id.ToString()));

        var readOnly = WebFixtureBase.CallerWith(SystemClientScope.Instance, FleetoRoles.ReadOnly);
        Assert.False((await Pending.RejectAsync(readOnly, [other.Id])).Success);
        Assert.True(await db.Endpoints.AnyAsync(e => e.Id == other.Id));
    }
}
