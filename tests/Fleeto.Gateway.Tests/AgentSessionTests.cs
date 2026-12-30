using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Gateway.Tls;
using Fleeto.Protocol.Agent.V1;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using ProtoTier = Fleeto.Protocol.Agent.V1.Tier;

namespace Fleeto.Gateway.Tests;

/// <summary>
/// Guarantees the session rules of the gateway: batches are stored once and acknowledged every time, agent-only endpoints
/// store no results and never receive a managed configuration (tier enforcement, layer 3), renewals must keep the
/// connection key, a live identity cannot be cloned while a dead connection is replaced, and revocation closes a live
/// session at once.
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class AgentSessionTests
{
    private readonly GatewayFixture _fixture;

    public AgentSessionTests(GatewayFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Hello_marks_the_endpoint_online_and_closing_marks_it_offline()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();

        using var session = await harness.OpenAsync(endpoint);
        var ack = await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.HelloAck);
        Assert.Equal(endpoint.Id.ToString("D"), ack.HelloAck.EndpointId);
        await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.InventoryRequest);
        Assert.True((await ReadEndpointAsync(endpoint.Id)).IsOnline);

        await harness.Manager.CloseAsync(session);

        var stored = await ReadEndpointAsync(endpoint.Id);
        Assert.False(stored.IsOnline);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var kinds = await db.EndpointEvents.Where(e => e.EndpointId == endpoint.Id).OrderBy(e => e.Id).Select(e => e.Kind).ToListAsync();
        Assert.Equal([EndpointEventKind.Connected, EndpointEventKind.Disconnected], kinds);
    }

    [Fact]
    public async Task Batch_ingest_is_idempotent()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        using var session = await harness.OpenAsync(endpoint);
        GatewayHarness.Drain(session);

        var batch = Batch(sequence: 7, results: 3);
        await harness.Manager.HandleAsync(session, new AgentMessage { CheckResults = batch }, CancellationToken.None);
        await harness.Manager.HandleAsync(session, new AgentMessage { CheckResults = batch }, CancellationToken.None);

        var acks = GatewayHarness.Drain(session).Where(m => m.BodyCase == ServerMessage.BodyOneofCase.BatchAck).ToList();
        Assert.Equal(2, acks.Count);
        Assert.All(acks, a => Assert.Equal(7UL, a.BatchAck.Sequence));

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(3, await db.CheckResults.CountAsync(r => r.EndpointId == endpoint.Id));
        Assert.Equal(1, await db.IngestBatches.CountAsync(b => b.EndpointId == endpoint.Id));
        var result = await db.CheckResults.FirstAsync(r => r.EndpointId == endpoint.Id);
        Assert.Equal(endpoint.ClientId, result.ClientId);
        Assert.Contains(endpoint.Id.ToString(), _fixture.Database.Bus.PayloadsFor(Core.Interfaces.NotificationChannels.CheckResults));
    }

    [Fact]
    public async Task A_process_list_is_stored_bounded_and_cleaned_with_its_result()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        using var session = await harness.OpenAsync(endpoint);
        GatewayHarness.Drain(session);

        var batch = Batch(sequence: 1, results: 2);
        var listed = batch.Results[0];
        listed.Processes.Add(new ProcessSample { Pid = 4321, Name = "sqlservr.exe", User = @"NT SERVICE\MSSQLSERVER", CpuPercent = 71.24, MemoryBytes = 2_147_483_648 });
        listed.Processes.Add(new ProcessSample { Pid = 9, Name = "", CpuPercent = 50 });
        listed.Processes.Add(new ProcessSample { Pid = 10, Name = "runaway" + new string('x', 500), CpuPercent = 400 });
        for (var i = 0; i < 20; i++)
        {
            listed.Processes.Add(new ProcessSample { Pid = (uint)(100 + i), Name = $"p{i}", CpuPercent = double.NaN });
        }

        await harness.Manager.HandleAsync(session, new AgentMessage { CheckResults = batch }, CancellationToken.None);
        await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.BatchAck);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var stored = await db.CheckResults.Where(r => r.EndpointId == endpoint.Id).ToListAsync();
        var withList = Assert.Single(stored, r => r.ProcessesJson is not null);
        Assert.Equal(listed.CheckId, withList.CheckDefinitionId.ToString());
        var processes = Core.Domain.ProcessListRules.Parse(withList.ProcessesJson);
        Assert.Equal(Core.Domain.ProcessListRules.MaxProcesses, processes.Count);
        Assert.Equal(new Core.Domain.ProcessEntry(4321, "sqlservr.exe", @"NT SERVICE\MSSQLSERVER", 71.2, 2_147_483_648), processes[0]);
        Assert.Equal(100, processes[1].CpuPercent);
        Assert.Equal(Core.Domain.ProcessListRules.MaxNameLength, processes[1].Name.Length);
        Assert.Null(processes[2].CpuPercent);
    }

    [Fact]
    public async Task Script_output_is_stored_cleaned_and_unchanged_output_keeps_only_its_size()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        using var session = await harness.OpenAsync(endpoint);
        GatewayHarness.Drain(session);

        var batch = Batch(sequence: 1, results: 3);
        batch.Results[0].ScriptOutput = new ScriptOutput { Stdout = "line one\nline\0two", Stderr = "warning", TotalBytes = 26, LimitBytes = 8192 };
        batch.Results[1].ScriptOutput = new ScriptOutput { TotalBytes = 26, LimitBytes = 8192, Unchanged = true };
        // An agent that ignores the largest limit is bounded by the gateway.
        batch.Results[2].ScriptOutput = new ScriptOutput
        {
            Stdout = new string('x', 300 * 1024), Stderr = "lost", TotalBytes = 400 * 1024, LimitBytes = 1024 * 1024
        };

        await harness.Manager.HandleAsync(session, new AgentMessage { CheckResults = batch }, CancellationToken.None);
        await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.BatchAck);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var stored = await db.CheckResults.Where(r => r.EndpointId == endpoint.Id).OrderBy(r => r.Id).ToListAsync();
        Assert.Equal("line one\nlinetwo", stored[0].Output);
        Assert.Equal("warning", stored[0].ErrorOutput);
        Assert.Equal(26, stored[0].OutputBytes);
        Assert.Equal(8192, stored[0].OutputLimitBytes);
        Assert.Null(stored[1].Output);
        Assert.Null(stored[1].ErrorOutput);
        Assert.Equal(26, stored[1].OutputBytes);
        Assert.Equal(Core.Domain.ScriptOutputRules.MaxLimitKb * 1024, stored[2].Output!.Length);
        Assert.Equal(string.Empty, stored[2].ErrorOutput);
        Assert.Equal(Core.Domain.ScriptOutputRules.MaxLimitKb * 1024, stored[2].OutputLimitBytes);
    }

    [Fact]
    public async Task Results_without_script_output_leave_its_columns_empty()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        using var session = await harness.OpenAsync(endpoint);
        GatewayHarness.Drain(session);

        await harness.Manager.HandleAsync(session, new AgentMessage { CheckResults = Batch(sequence: 1, results: 1) }, CancellationToken.None);
        await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.BatchAck);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var stored = await db.CheckResults.SingleAsync(r => r.EndpointId == endpoint.Id);
        Assert.Null(stored.Output);
        Assert.Null(stored.ErrorOutput);
        Assert.Null(stored.OutputBytes);
        Assert.Null(stored.OutputLimitBytes);
    }

    [Fact]
    public async Task Results_of_an_agent_only_endpoint_are_acknowledged_but_not_stored()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.AgentOnly);
        using var session = await harness.OpenAsync(endpoint);
        GatewayHarness.Drain(session);

        await harness.Manager.HandleAsync(session, new AgentMessage { CheckResults = Batch(sequence: 1, results: 5) }, CancellationToken.None);

        var ack = await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.BatchAck);
        Assert.Equal(1UL, ack.BatchAck.Sequence);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(0, await db.CheckResults.CountAsync(r => r.EndpointId == endpoint.Id));
        Assert.Equal(0, await db.IngestBatches.CountAsync(b => b.EndpointId == endpoint.Id));
    }

    [Fact]
    public async Task Agent_only_endpoint_never_receives_a_managed_configuration()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.AgentOnly);
        await StoreConfigAsync(endpoint, version: 3, ProtoTier.Managed);

        // Neither at Hello ...
        using var session = await harness.OpenAsync(endpoint, configVersion: 0);
        // ... nor on a notification ...
        await _fixture.Database.Bus.PublishAsync(Core.Interfaces.NotificationChannels.EndpointConfig, endpoint.Id.ToString());
        // ... nor on a catch-up.
        await harness.Manager.CatchUpConfigsAsync(CancellationToken.None);

        Assert.DoesNotContain(GatewayHarness.Drain(session), m => m.BodyCase == ServerMessage.BodyOneofCase.Config);
    }

    [Fact]
    public async Task Managed_endpoint_receives_a_newer_configuration_once()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        await StoreConfigAsync(endpoint, version: 2, ProtoTier.Managed);

        // Delivered at Hello ...
        using var session = await harness.OpenAsync(endpoint, configVersion: 1);
        Assert.Contains(GatewayHarness.Drain(session), m => m.BodyCase == ServerMessage.BodyOneofCase.Config);

        // ... and not again for the same version.
        await _fixture.Database.Bus.PublishAsync(Core.Interfaces.NotificationChannels.EndpointConfig, endpoint.Id.ToString());
        Assert.DoesNotContain(GatewayHarness.Drain(session), m => m.BodyCase == ServerMessage.BodyOneofCase.Config);

        await harness.Manager.CloseAsync(session);
        await StoreConfigAsync(endpoint, version: 2, ProtoTier.Managed, replace: true);
        using var next = await harness.OpenAsync(endpoint, configVersion: 1);
        var configs = GatewayHarness.Drain(next).Where(m => m.BodyCase == ServerMessage.BodyOneofCase.Config).ToList();
        var config = Assert.Single(configs);
        Assert.Equal(2UL, AgentConfig.Parser.ParseFrom(config.Config.Payload).Version);
    }

    [Fact]
    public async Task Renewal_with_a_different_key_is_refused_without_a_signing_request()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        using var session = harness.NewSession(credential.Identity(endpoint.Id));
        Assert.True(await harness.Manager.OpenAsync(session, GatewayHarness.Hello(), CancellationToken.None));

        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var foreignCsr = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=agent", otherKey, HashAlgorithmName.SHA256)
            .CreateSigningRequest();
        await harness.Manager.HandleAsync(session, new AgentMessage
        {
            RenewCertificate = new RenewCertificateRequest { CsrDer = ByteString.CopyFrom(foreignCsr) }
        }, CancellationToken.None);

        var response = await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.RenewCertificate);
        Assert.True(response.RenewCertificate.CertificateDer.IsEmpty);
        Assert.Contains("same key", response.RenewCertificate.Error);
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.False(await db.SigningRequests.AnyAsync(r => r.SubjectId == endpoint.Id));
    }

    [Fact]
    public async Task Renewal_with_the_connection_key_returns_the_new_certificate_and_allows_it()
    {
        await using var signer = new FakeSigner(_fixture);
        using var harness = _fixture.CreateHarness(o => o.SigningTimeoutSeconds = 10);
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        using var session = harness.NewSession(credential.Identity(endpoint.Id));
        Assert.True(await harness.Manager.OpenAsync(session, GatewayHarness.Hello(), CancellationToken.None));

        var response = await harness.Manager.RenewAsync(session, credential.Csr(), CancellationToken.None);

        Assert.Equal(string.Empty, response.RenewCertificate.Error);
        using var renewed = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(
            response.RenewCertificate.CertificateDer.ToByteArray());
        Assert.Equal(AllowListDecision.Accepted, harness.AllowList.Authorize(renewed, out _));
    }

    [Fact]
    public async Task Second_connection_is_refused_while_the_live_session_answers_its_ping()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        using var live = harness.NewSession(credential.Identity(endpoint.Id), "192.0.2.1");
        Assert.True(await harness.Manager.OpenAsync(live, GatewayHarness.Hello(), CancellationToken.None));

        // The live agent answers pings.
        var responder = Task.Run(async () =>
        {
            var ping = await GatewayHarness.ReadUntilAsync(live, ServerMessage.BodyOneofCase.Ping);
            await harness.Manager.HandleAsync(live, new AgentMessage { Pong = new Pong { Nonce = ping.Ping.Nonce } }, CancellationToken.None);
        });

        using var clone = harness.NewSession(credential.Identity(endpoint.Id), "203.0.113.9");
        Assert.False(await harness.Manager.OpenAsync(clone, GatewayHarness.Hello(), CancellationToken.None));
        await responder;

        var disconnect = await GatewayHarness.ReadUntilAsync(clone, ServerMessage.BodyOneofCase.Disconnect);
        Assert.Equal(DisconnectCode.DuplicateIdentity, disconnect.Disconnect.Code);
        Assert.False(live.IsClosing);
        Assert.True(harness.Manager.TryGetSession(endpoint.Id, out var registered));
        Assert.Same(live, registered);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var duplicate = await db.EndpointEvents.SingleAsync(e => e.EndpointId == endpoint.Id && e.Kind == EndpointEventKind.DuplicateIdentity);
        Assert.Contains("203.0.113.9", duplicate.Detail);
        Assert.Contains("192.0.2.1", duplicate.Detail);
    }

    [Fact]
    public async Task Silent_previous_session_is_replaced_by_the_new_connection()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        using var dropped = harness.NewSession(credential.Identity(endpoint.Id), "192.0.2.1");
        Assert.True(await harness.Manager.OpenAsync(dropped, GatewayHarness.Hello(), CancellationToken.None));

        using var reconnect = harness.NewSession(credential.Identity(endpoint.Id), "192.0.2.1");
        Assert.True(await harness.Manager.OpenAsync(reconnect, GatewayHarness.Hello(), CancellationToken.None));

        Assert.True(dropped.IsClosing);
        Assert.True(harness.Manager.TryGetSession(endpoint.Id, out var registered));
        Assert.Same(reconnect, registered);

        // The replaced session closing later must not mark the endpoint offline.
        await harness.Manager.CloseAsync(dropped);
        Assert.True((await ReadEndpointAsync(endpoint.Id)).IsOnline);
    }

    [Fact]
    public async Task Revocation_closes_the_live_session_at_once()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        using var session = harness.NewSession(credential.Identity(endpoint.Id));
        Assert.True(await harness.Manager.OpenAsync(session, GatewayHarness.Hello(), CancellationToken.None));

        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            await db.AgentCertificates.Where(c => c.EndpointId == endpoint.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, DateTime.UtcNow));
        }

        await harness.AllowList.ReloadAsync(CancellationToken.None, endpoint.Id);

        var disconnect = await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.Disconnect);
        Assert.Equal(DisconnectCode.Revoked, disconnect.Disconnect.Code);
    }

    /// <summary>An expired certificate can be recovered, so the agent is told to connect again and never that it is revoked.</summary>
    [Fact]
    public async Task A_certificate_that_expires_during_the_session_asks_the_agent_to_connect_again()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        var credential = await _fixture.IssueAsync(endpoint);
        var identity = credential.Identity(endpoint.Id) with { ExpiresAt = _fixture.Database.Time.GetUtcNow().UtcDateTime.AddSeconds(-1) };
        using var session = harness.NewSession(identity);
        Assert.True(await harness.Manager.OpenAsync(session, GatewayHarness.Hello(), CancellationToken.None));

        harness.Manager.Sweep();

        var disconnect = await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.Disconnect);
        Assert.Equal(DisconnectCode.Reconnect, disconnect.Disconnect.Code);
    }

    [Fact]
    public async Task Moving_the_endpoint_to_another_client_lets_the_agent_reconnect_and_loses_no_batch()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        var credential = await _fixture.IssueAsync(endpoint);
        Assert.True(await harness.AllowList.ReloadAsync(CancellationToken.None));
        using var session = harness.NewSession(credential.Identity(endpoint.Id));
        Assert.True(await harness.Manager.OpenAsync(session, GatewayHarness.Hello(), CancellationToken.None));
        GatewayHarness.Drain(session);

        var target = await _fixture.Database.CreateSiteAsync((await _fixture.Database.CreateClientAsync()).Id);
        await using (var command = _fixture.Database.DataSource.CreateCommand("SELECT fleeto_move_endpoint($1, $2, false, now())"))
        {
            command.Parameters.AddWithValue(endpoint.Id);
            command.Parameters.AddWithValue(target.Id);
            Assert.IsType<DBNull>(await command.ExecuteScalarAsync());
        }

        // The old session still writes under the old client: refused by the database, so not acknowledged, and the agent keeps the batch.
        var batch = Batch(sequence: 3, results: 2);
        await harness.Manager.HandleAsync(session, new AgentMessage { CheckResults = batch }, CancellationToken.None);
        Assert.DoesNotContain(GatewayHarness.Drain(session), m => m.BodyCase == ServerMessage.BodyOneofCase.BatchAck);

        await harness.AllowList.ReloadAsync(CancellationToken.None, endpoint.Id);
        var disconnect = await GatewayHarness.ReadUntilAsync(session, ServerMessage.BodyOneofCase.Disconnect);
        Assert.Equal(DisconnectCode.Reconnect, disconnect.Disconnect.Code);
        await harness.Manager.CloseAsync(session);

        using var next = harness.NewSession(credential.Identity(endpoint.Id));
        Assert.True(await harness.Manager.OpenAsync(next, GatewayHarness.Hello(), CancellationToken.None));
        await harness.Manager.HandleAsync(next, new AgentMessage { CheckResults = batch }, CancellationToken.None);
        await GatewayHarness.ReadUntilAsync(next, ServerMessage.BodyOneofCase.BatchAck);
        await using (var db = _fixture.Database.DbFactory.CreateSystem())
        {
            var clients = await db.CheckResults.Where(r => r.EndpointId == endpoint.Id).Select(r => r.ClientId).ToListAsync();
            Assert.Equal([target.ClientId, target.ClientId], clients);
        }

        // The new session is right, so another reload leaves it alone.
        await harness.AllowList.ReloadAsync(CancellationToken.None, endpoint.Id);
        Assert.False(next.IsClosing);
    }

    [Fact]
    public async Task Inventory_is_stored_with_camel_case_json_and_updates_the_endpoint()
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync();
        using var session = await harness.OpenAsync(endpoint);

        var inventory = new Inventory
        {
            Hostname = "SRV-NEW\0\n\u202e",
            Os = new OsInfo { Platform = "windows", Name = "Windows Server 2022 Standard", Version = "10.0.20348", IsServer = true, Architecture = "amd64" },
            Manufacturer = new string('M', 500),
            CpuCores = 8,
            MemoryTotalBytes = 16UL << 30,
            BootTime = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-2)),
            Disks = { new Disk { Mount = "C:", Filesystem = "NTFS", TotalBytes = 100, FreeBytes = 40 } },
            NetworkInterfaces = { new NetworkInterface { Name = "Ethernet", MacAddress = "00:11:22:33:44:55", IpAddresses = { "192.0.2.5" } } },
            Software = { new SoftwareItem { Name = "Fleeto agent", Version = "0.1.0", Publisher = "Steaan", InstallDate = "20260914" } },
            Services = { new ServiceItem { Name = "Spooler", DisplayName = "Print Spooler", StartType = "automatic", State = "running" } },
            Action1AgentId = "ef17c844-5b7c-4b32-9724-f2716b596639",
            Desktop = "none",
            WindowsUpdate = "policy"
        };
        // An agent of its own making can send more software than the agent of Fleeto ever does.
        inventory.Software.AddRange(Enumerable.Range(0, PackageInventory.MaxSoftware).Select(i => new SoftwareItem { Name = $"extra-{i}", Version = "1" }));
        await harness.Manager.HandleAsync(session, new AgentMessage { Inventory = new InventoryReport { Hash = "abc", Inventory = inventory } },
            CancellationToken.None);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var snapshot = await db.InventorySnapshots.SingleAsync(i => i.EndpointId == endpoint.Id);
        Assert.Equal("abc", snapshot.Hash);
        Assert.Equal(200, snapshot.Manufacturer.Length);
        Assert.Contains("\"freeBytes\"", snapshot.DisksJson);
        Assert.Contains("\"macAddress\"", snapshot.NetworkInterfacesJson);
        Assert.Contains("\"installDate\"", snapshot.SoftwareJson);
        using (var software = System.Text.Json.JsonDocument.Parse(snapshot.SoftwareJson))
        {
            Assert.Equal(PackageInventory.MaxSoftware, software.RootElement.GetArrayLength());
        }

        Assert.Contains("Print Spooler", snapshot.ServicesJson);
        Assert.Contains("\"startType\"", snapshot.ServicesJson);
        // The Action1 agent of the endpoint (0.4.0): how patch state is matched to this endpoint.
        Assert.Equal("ef17c844-5b7c-4b32-9724-f2716b596639", snapshot.Action1AgentId);
        // Whether the endpoint has a desktop (0.6.0): without one, remote control is not offered.
        Assert.Equal("none", snapshot.Desktop);
        // Where automatic Windows Update stands (0.7.0); a value the server does not know is stored as nothing.
        Assert.Equal("policy", snapshot.WindowsUpdate);
        Assert.Equal(string.Empty, Core.Domain.WindowsUpdateRules.NormalizeState("off; DROP TABLE"));
        var stored = await ReadEndpointAsync(endpoint.Id);
        Assert.Equal("SRV-NEW", stored.Hostname);
        // What the agent reports never changes the class that applies.
        Assert.Equal(EndpointClass.Server, stored.ReportedClass);
        Assert.Equal(EndpointClass.Workstation, stored.DetectedClass);

        // A reconnect with the same inventory hash is not asked for the inventory again.
        await harness.Manager.CloseAsync(session);
        using var reconnect = harness.NewSession(new AgentIdentity(endpoint.Id, "other", "key", DateTime.UtcNow.AddDays(1)));
        Assert.True(await harness.Manager.OpenAsync(reconnect, GatewayHarness.Hello(inventoryHash: "abc"), CancellationToken.None));
        Assert.DoesNotContain(GatewayHarness.Drain(reconnect), m => m.BodyCase == ServerMessage.BodyOneofCase.InventoryRequest);
    }

    /// <summary>
    /// The Action1 id an agent reports is stored only when it has the form of an Action1 id, a GUID, in lower case without
    /// braces as the agent itself reports it; anything else is stored as no Action1 agent. Which client the id belongs to
    /// is never decided here (see Action1EndpointMoveTests in Fleeto.Workers.Tests).
    /// </summary>
    [Theory]
    [InlineData("ef17c844-5b7c-4b32-9724-f2716b596639", "ef17c844-5b7c-4b32-9724-f2716b596639")]
    [InlineData(" {EF17C844-5B7C-4B32-9724-F2716B596639} ", "ef17c844-5b7c-4b32-9724-f2716b596639")]
    [InlineData("ef17c8445b7c4b329724f2716b596639", "")]
    [InlineData("a1-agent", "")]
    [InlineData("ef17c844-5b7c-4b32-9724-f2716b596639/../../organizations", "")]
    [InlineData("", "")]
    public async Task Only_an_Action1_agent_id_in_the_form_of_a_GUID_is_stored_from_the_inventory(string reported, string stored)
    {
        using var harness = _fixture.CreateHarness();
        var endpoint = await _fixture.CreateEndpointAsync(EndpointTier.Managed);
        using (var session = await harness.OpenAsync(endpoint))
        {
            await harness.Manager.HandleAsync(session, new AgentMessage
            {
                Inventory = new InventoryReport
                {
                    Hash = Guid.NewGuid().ToString("N"),
                    Inventory = new Inventory { Hostname = "H", Action1AgentId = reported }
                }
            }, CancellationToken.None);
            await harness.Manager.CloseAsync(session);
        }

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(stored, (await db.InventorySnapshots.AsNoTracking().SingleAsync(i => i.EndpointId == endpoint.Id)).Action1AgentId);
    }

    private static CheckResultBatch Batch(ulong sequence, int results)
    {
        var batch = new CheckResultBatch { Sequence = sequence };
        for (var i = 0; i < results; i++)
        {
            batch.Results.Add(new Protocol.Agent.V1.CheckResult
            {
                CheckId = Guid.NewGuid().ToString(),
                ConfigVersion = 1,
                CollectedAt = Timestamp.FromDateTime(DateTime.UtcNow),
                Value = i * 1.5,
                Target = "C:",
                Detail = new string('d', 2000)
            });
        }

        return batch;
    }

    private async Task StoreConfigAsync(Endpoint endpoint, long version, ProtoTier tier, bool replace = false)
    {
        if (replace)
        {
            await using var cleanup = _fixture.Database.DbFactory.CreateSystem();
            await cleanup.EndpointConfigs.Where(c => c.EndpointId == endpoint.Id).ExecuteDeleteAsync();
        }

        var config = new AgentConfig
        {
            InstanceId = _fixture.Database.InstanceId.ToString("D"),
            EndpointId = endpoint.Id.ToString("D"),
            Version = (ulong)version,
            IssuedAt = Timestamp.FromDateTime(DateTime.UtcNow),
            Tier = tier,
            HeartbeatIntervalSeconds = 30,
            InventoryIntervalSeconds = 3600
        };
        if (tier == ProtoTier.Managed)
        {
            config.Checks.Add(new CheckSpec { Id = Guid.NewGuid().ToString(), Type = Protocol.Agent.V1.CheckType.CpuUsage, IntervalSeconds = 300 });
        }

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        db.EndpointConfigs.Add(new EndpointConfig
        {
            EndpointId = endpoint.Id,
            ClientId = endpoint.ClientId,
            Version = version,
            Payload = config.ToByteArray(),
            Signature = RandomNumberGenerator.GetBytes(64),
            KeyId = "test",
            ContentHash = "test",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task<Endpoint> ReadEndpointAsync(Guid endpointId)
    {
        await using var db = _fixture.Database.DbFactory.CreateSystem();
        return await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpointId);
    }
}
