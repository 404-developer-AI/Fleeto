using System.Net;
using System.Text;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Integrations;
using Fleeto.Infrastructure.Integrations.Action1;
using Fleeto.Workers.Hosting;
using Fleeto.Workers.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>
/// Guarantees of the integration sync (0.4.0): the workers are the only containers that can reach an external product,
/// so a connection test an admin asked for is run here, its result and the organizations are written back, and a failure
/// leaves a message the admin can act on instead of an empty screen.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class IntegrationSyncTests
{
    private readonly WorkersFixture _fixture;

    public IntegrationSyncTests(WorkersFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<Integration> SeedAsync(bool requested = true, bool enabled = true)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.Integrations.RemoveRange(await db.Integrations.ToListAsync());
        await db.SaveChangesAsync();

        var integration = new Integration
        {
            Id = Guid.NewGuid(),
            Type = IntegrationType.Action1,
            Region = Action1Region.Europe,
            CredentialName = "api-key-sync@action1.com",
            Enabled = enabled,
            SyncRequestedAt = requested ? _fixture.Now : null,
            CreatedAt = _fixture.Now,
            UpdatedAt = _fixture.Now
        };
        integration.EncryptedCredentials = IntegrationCredentials.Protect(_fixture.Db.SecretProtector, integration.Id,
            new Action1Credentials(integration.CredentialName, "sync-secret"));
        db.Integrations.Add(integration);
        await db.SaveChangesAsync();
        return integration;
    }

    private IntegrationSyncService Service(StubHandler handler) =>
        new(_fixture.Db.DbFactory, _fixture.Db.Bus,
            new Action1ClientFactory(_fixture.Db.SecretProtector, _fixture.Db.Time, NullLoggerFactory.Instance,
                IntegrationBudgets.WorkerRequestsPerMinute, () => handler),
            _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<IntegrationSyncService>.Instance);

    private async Task<Integration> ReadAsync(Guid id)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.Integrations.AsNoTracking().SingleAsync(i => i.Id == id);
    }

    [Fact]
    public async Task A_requested_test_is_run_and_its_organizations_are_stored()
    {
        var integration = await SeedAsync();
        var handler = new StubHandler();

        await Service(handler).SyncAsync(CancellationToken.None);

        var stored = await ReadAsync(integration.Id);
        Assert.Equal(IntegrationStatus.Ok, stored.Status);
        Assert.Null(stored.StatusMessage);
        Assert.Null(stored.SyncRequestedAt);
        // PostgreSQL keeps microseconds, so compare the moment, not the tick.
        Assert.NotNull(stored.LastSuccessAt);
        Assert.True((stored.LastSuccessAt!.Value - _fixture.Now).Duration() < TimeSpan.FromSeconds(1));
        Assert.Contains("Contoso", stored.TenantsJson);
        Assert.NotNull(stored.TenantsUpdatedAt);
    }

    [Fact]
    public async Task A_failure_leaves_the_message_of_the_product_and_marks_the_integration_failing()
    {
        var integration = await SeedAsync();
        var handler = new StubHandler { TokenStatus = HttpStatusCode.Unauthorized };

        await Service(handler).SyncAsync(CancellationToken.None);

        var stored = await ReadAsync(integration.Id);
        Assert.Equal(IntegrationStatus.Failing, stored.Status);
        Assert.Contains("Settings, Integrations", stored.StatusMessage);
        Assert.Null(stored.SyncRequestedAt);
        Assert.Null(stored.LastSuccessAt);
        Assert.NotNull(stored.LastAttemptAt);
    }

    [Fact]
    public async Task The_name_of_a_mapped_organization_follows_what_the_product_calls_it()
    {
        var integration = await SeedAsync();
        var client = await _fixture.Db.CreateClientAsync("SYN" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant());
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(),
                IntegrationId = integration.Id,
                ClientId = client.Id,
                ExternalTenantId = "org-1",
                ExternalTenantName = "The old name",
                CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        await Service(new StubHandler()).SyncAsync(CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        var mapping = await read.IntegrationMappings.AsNoTracking().SingleAsync(m => m.IntegrationId == integration.Id);
        Assert.Equal("Contoso", mapping.ExternalTenantName);
    }

    [Fact]
    public async Task An_integration_that_is_switched_off_is_left_alone_unless_an_admin_asks()
    {
        var integration = await SeedAsync(requested: false, enabled: false);
        var handler = new StubHandler();

        await Service(handler).SyncAsync(CancellationToken.None);

        Assert.Equal(0, handler.Calls);
        var stored = await ReadAsync(integration.Id);
        Assert.Equal(IntegrationStatus.Unknown, stored.Status);
        Assert.Null(stored.TenantsUpdatedAt);
    }

    [Fact]
    public async Task Nothing_is_asked_of_the_product_when_the_organizations_are_still_fresh()
    {
        var integration = await SeedAsync(requested: false);
        await Service(new StubHandler()).SyncAsync(CancellationToken.None);
        var handler = new StubHandler();

        // The first pass read them; a second pass right after does not ask again.
        await Service(handler).SyncAsync(CancellationToken.None);

        Assert.Equal(0, handler.Calls);
        Assert.Equal(IntegrationStatus.Ok, (await ReadAsync(integration.Id)).Status);
    }

    /// <summary>Answers like Action1 does, and counts what was asked.</summary>
    [Fact]
    public async Task The_agent_installer_link_is_read_where_the_product_offers_it_and_a_pasted_one_is_kept()
    {
        var integration = await SeedAsync();
        const string url = "https://app.eu.action1.com/agent/9f2c/Windows/agent(Contoso).msi";
        var client = await _fixture.Db.CreateClientAsync("AIL" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var pasted = await _fixture.Db.CreateClientAsync("AIP" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = client.Id, ExternalTenantId = "org-1",
                ExternalTenantName = "Contoso", CreatedAt = _fixture.Now
            });
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = pasted.Id, ExternalTenantId = "org-2",
                ExternalTenantName = "Fabrikam", AgentInstallerUrl = "https://app.eu.action1.com/agent/typed/Windows/agent.msi",
                CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        await Service(new StubHandler { AgentInstaller = url }).SyncAsync(CancellationToken.None);

        await using (var read = _fixture.Db.DbFactory.CreateSystem())
        {
            var mappings = await read.IntegrationMappings.AsNoTracking().Where(m => m.IntegrationId == integration.Id).ToListAsync();
            Assert.Equal(url, mappings.Single(m => m.ClientId == client.Id).AgentInstallerUrl);
            Assert.All(mappings, m => Assert.NotNull(m.AgentInstallerReadAt));
        }

        // The product stops offering a link: what is stored stays, so an admin's own link is never thrown away.
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            foreach (var mapping in await db.IntegrationMappings.Where(m => m.IntegrationId == integration.Id).ToListAsync())
            {
                mapping.AgentInstallerReadAt = _fixture.Now - IntegrationSyncService.AgentInstallerInterval - TimeSpan.FromMinutes(1);
            }

            var row = await db.Integrations.SingleAsync(i => i.Id == integration.Id);
            row.SyncRequestedAt = _fixture.Now;
            await db.SaveChangesAsync();
        }

        await Service(new StubHandler()).SyncAsync(CancellationToken.None);

        await using var after = _fixture.Db.DbFactory.CreateSystem();
        var kept = await after.IntegrationMappings.AsNoTracking().Where(m => m.IntegrationId == integration.Id).ToListAsync();
        Assert.Equal(url, kept.Single(m => m.ClientId == client.Id).AgentInstallerUrl);
        Assert.Equal("https://app.eu.action1.com/agent/typed/Windows/agent.msi", kept.Single(m => m.ClientId == pasted.Id).AgentInstallerUrl);
    }

    [Fact]
    public async Task A_tenant_without_an_installer_link_is_asked_again_after_an_hour_one_with_a_link_after_a_day()
    {
        var integration = await SeedAsync();
        var without = await _fixture.Db.CreateClientAsync("AIW" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var with = await _fixture.Db.CreateClientAsync("AIH" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        var twoHoursAgo = _fixture.Now - TimeSpan.FromHours(2);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = without.Id, ExternalTenantId = "org-1",
                ExternalTenantName = "Contoso", AgentInstallerReadAt = twoHoursAgo, CreatedAt = _fixture.Now
            });
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = with.Id, ExternalTenantId = "org-2",
                ExternalTenantName = "Fabrikam", AgentInstallerUrl = "https://app.eu.action1.com/agent/typed/Windows/agent.msi",
                AgentInstallerReadAt = twoHoursAgo, CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        const string url = "https://app.eu.action1.com/agent/6e1c/Windows/agent(_000__Contoso).msi";
        await Service(new StubHandler { AgentInstaller = url }).SyncAsync(CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        var mappings = await read.IntegrationMappings.AsNoTracking().Where(m => m.IntegrationId == integration.Id).ToListAsync();
        Assert.Equal(url, mappings.Single(m => m.ClientId == without.Id).AgentInstallerUrl);
        var kept = mappings.Single(m => m.ClientId == with.Id);
        Assert.Equal(twoHoursAgo, kept.AgentInstallerReadAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task A_missing_installer_link_is_read_every_hour_without_reading_the_organizations_again()
    {
        var integration = await SeedAsync(requested: false);
        var client = await _fixture.Db.CreateClientAsync("AIR" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            var row = await db.Integrations.SingleAsync(i => i.Id == integration.Id);
            row.TenantsUpdatedAt = _fixture.Now - TimeSpan.FromHours(1);
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = client.Id, ExternalTenantId = "org-1",
                ExternalTenantName = "Contoso", AgentInstallerReadAt = _fixture.Now - TimeSpan.FromMinutes(61), CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        const string url = "https://app.eu.action1.com/agent/6e1c/Windows/agent(_000__Contoso).msi";
        var handler = new StubHandler { AgentInstaller = url };
        await Service(handler).SyncAsync(CancellationToken.None);

        Assert.Equal(0, handler.TenantCalls);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(url, (await read.IntegrationMappings.AsNoTracking().SingleAsync(m => m.ClientId == client.Id)).AgentInstallerUrl);
    }

    [Fact]
    public async Task A_connection_test_asks_for_a_missing_installer_link_at_once()
    {
        var integration = await SeedAsync();
        var client = await _fixture.Db.CreateClientAsync("AIT" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant());
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = client.Id, ExternalTenantId = "org-1",
                ExternalTenantName = "Contoso", AgentInstallerReadAt = _fixture.Now - TimeSpan.FromMinutes(5), CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        const string url = "https://app.eu.action1.com/agent/6e1c/Windows/agent(_000__Contoso).msi";
        await Service(new StubHandler { AgentInstaller = url }).SyncAsync(CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(url, (await read.IntegrationMappings.AsNoTracking().SingleAsync(m => m.ClientId == client.Id)).AgentInstallerUrl);
    }

    [Fact]
    public async Task A_link_read_for_the_earlier_organization_is_never_stored_for_the_new_one()
    {
        const string link = "https://app.eu.action1.com/agent/1111/Windows/agent.msi";
        var integration = await SeedAsync();
        var client = await _fixture.Db.CreateClientAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.IntegrationMappings.Add(new IntegrationMapping
            {
                Id = Guid.NewGuid(), IntegrationId = integration.Id, ClientId = client.Id, ExternalTenantId = "org-1", ExternalTenantName = "Contoso", CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        // An admin maps the client to another organization while the workers wait for the link of the first one.
        var handler = new StubHandler
        {
            AgentInstaller = link,
            OnInstaller = async () =>
            {
                await using var db = _fixture.Db.DbFactory.CreateSystem();
                await db.IntegrationMappings.Where(m => m.ClientId == client.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(m => m.ExternalTenantId, "org-2").SetProperty(m => m.ExternalTenantName, "Fabrikam"));
            }
        };
        await Service(handler).SyncAsync(CancellationToken.None);

        await using var read = _fixture.Db.DbFactory.CreateSystem();
        var mapping = await read.IntegrationMappings.SingleAsync(m => m.ClientId == client.Id);
        Assert.Equal(("org-2", "", null), (mapping.ExternalTenantId, mapping.AgentInstallerUrl, mapping.AgentInstallerReadAt));
        Assert.Equal(IntegrationStatus.Ok, (await ReadAsync(integration.Id)).Status);
    }

    [Fact]
    public async Task Odd_organizations_are_left_out_or_cut_and_do_not_fail_the_list()
    {
        var integration = await SeedAsync();
        var handler = new StubHandler
        {
            Tenants = "[" + string.Join(",",
                """{"id":"org-1","name":"Contoso"}""", """{"id":"org-1","name":"Contoso again"}""", """{"id":"bad\u0000id","name":"x"}""",
                """{"id":"org-3","name":"half \ud83d"}""", """{"id":"org-4","name":"nul \u0000"}""",
                "{\"id\":\"org-5\",\"name\":\"" + new string('n', 5000) + "\"}") + "]"
        };

        await Service(handler).SyncAsync(CancellationToken.None);

        var stored = await ReadAsync(integration.Id);
        Assert.Equal((IntegrationStatus.Ok, null), (stored.Status, stored.SyncRequestedAt));
        var ids = System.Text.Json.JsonDocument.Parse(stored.TenantsJson).RootElement.EnumerateArray().ToList();
        Assert.Equal(["org-1", "org-3", "org-4", "org-5"], ids.Select(t => t.GetProperty("id").GetString()));
        Assert.Equal("Contoso", ids[0].GetProperty("name").GetString());
        Assert.Equal(ExternalTenants.MaxNameLength, ids[3].GetProperty("name").GetString()!.Length);
    }

    [Fact]
    public async Task An_answer_Fleeto_cannot_handle_shows_as_a_failure_and_is_not_read_again_every_minute()
    {
        var integration = await SeedAsync();

        var handler = new StubHandler { Break = true };
        var service = Service(handler);

        await service.SyncAsync(CancellationToken.None);

        var stored = await ReadAsync(integration.Id);
        Assert.Equal((IntegrationStatus.Failing, null), (stored.Status, stored.SyncRequestedAt));
        Assert.Contains("tries again", stored.StatusMessage);
        await service.SyncAsync(CancellationToken.None);
        await service.SyncAsync(CancellationToken.None);
        var calls = handler.TenantCalls;
        await service.SyncAsync(CancellationToken.None);
        Assert.Equal(calls, handler.TenantCalls);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        /// <summary>Runs while the workers wait for the installer link.</summary>
        public Func<Task>? OnInstaller { get; init; }

        /// <summary>The items of the list of organizations, word for word.</summary>
        public string Tenants { get; init; } = """[{"id":"org-1","name":"Contoso"},{"id":"org-2","name":"Fabrikam"}]""";

        /// <summary>Fails in a way the client does not turn into a message.</summary>
        public bool Break { get; init; }

        public int Calls { get; private set; }

        /// <summary>How often the organizations themselves were listed.</summary>
        public int TenantCalls { get; private set; }
        public HttpStatusCode TokenStatus { get; init; } = HttpStatusCode.OK;

        /// <summary>The Windows installer link Action1 hands out, or null when it does not offer one.</summary>
        public string? AgentInstaller { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (OnInstaller is not null && request.RequestUri!.AbsolutePath.Contains("/agent-installation/", StringComparison.Ordinal))
            {
                await OnInstaller();
            }

            return await AnswerAsync(request);
        }

        private Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
        {
            Calls++;
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth2/token", StringComparison.Ordinal))
            {
                return Task.FromResult(TokenStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, """{"access_token":"token","expires_in":3600,"token_type":"Bearer"}""")
                    : Json(TokenStatus, """{"user_message":"refused"}"""));
            }

            if (request.RequestUri.AbsolutePath.Contains("/agent-installation/", StringComparison.Ordinal))
            {
                // Action1 offers a link for the first organization only, as it does for an organization whose agent
                // deployment has not been set up.
                // The answer of Action1's OpenAPI document: GET /endpoints/agent-installation/{orgId}/WindowsMSI.
                return Task.FromResult(AgentInstaller is null || !request.RequestUri.AbsolutePath.EndsWith("/org-1/WindowsMSI", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.NotFound, """{"user_message":"unknown"}""")
                    : Json(HttpStatusCode.OK, $$"""
                        {"id":"WindowsMSI","type":"AgentInstallation","self":"/API/agent-installation/org-1/WindowsMSI","download_URL":"{{AgentInstaller}}"}
                        """));
            }

            TenantCalls++;
            return Break ? throw new InvalidOperationException("Not an answer") : Task.FromResult(Json(HttpStatusCode.OK, $$"""{"items":{{Tenants}},"total_items":2}"""));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
