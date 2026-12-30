using System.Buffers;
using System.Text.Json;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Protocol.Agent.V1;
using Npgsql;
using NpgsqlTypes;

namespace Fleeto.Gateway.Data;

/// <summary>What the gateway needs to know about an endpoint when its session opens.</summary>
public sealed record SessionStart(Guid ClientId, EndpointTier Tier, StoredConfig? NewerConfig, string? InventoryHash, UpdateRing Ring = UpdateRing.Standard);

/// <summary>A check run request that may be delivered to its agent now.</summary>
public sealed record DeliverableRunRequest(Guid Id, Guid EndpointId, Guid CheckDefinitionId);

/// <summary>An endpoint's latest signed configuration together with the endpoint's stored tier.</summary>
public sealed record StoredConfig(Guid EndpointId, long Version, byte[] Payload, byte[] Signature, string KeyId, EndpointTier Tier);

public enum IngestOutcome
{
    Stored,
    /// <summary>The sequence was stored before; nothing was written.</summary>
    Duplicate
}

/// <summary>
/// Hot-path SQL of the gateway, written directly against Npgsql. Touches only what the <c>fleeto_gateway</c> role is
/// granted (DatabaseGrants): Endpoints (select, update), InventorySnapshots, CheckResults (insert), IngestBatches,
/// EndpointEvents (insert), EndpointConfigs and AgentCertificates (select), CheckRunRequests (select, update), StorageScans
/// (select, insert), StorageScanRequests (select, update), PatchScans (select, insert), PatchScanRequests (select, update) and its own
/// GatewayHeartbeats row (select, insert, update; 0.9.0). Every statement is a constant.
/// </summary>
public sealed partial class GatewayStore
{
    private const int MaxJsonString = 1000;
    private const int MaxServices = 2000;

    private readonly NpgsqlDataSource _dataSource;

    public GatewayStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    /// <summary>
    /// Starts a run of the gateway (0.9.0, ARCHITECTURE.md §4, Online state and last seen). One gateway per instance, so at start no endpoint
    /// can have a live connection: every endpoint is marked offline, and one that the previous run left online gets the last sweep of that
    /// run as its last seen, the latest moment the previous run vouched for it. Then the heartbeat row is taken over with a new boot id, the
    /// previous run copied into it. One transaction. Returns the number of endpoints marked offline.
    /// </summary>
    public async Task<int> StartRunAsync(Guid bootId, DateTime now, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Guid? previousBoot = null;
        DateTime? previousSweptAt = null;
        var previousAgents = 0;
        await using (var read = new NpgsqlCommand("""
            SELECT "BootId", "SweptAt", "Agents" FROM "GatewayHeartbeats" WHERE "Id" = 1 FOR UPDATE
            """, connection, transaction))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                previousBoot = reader.GetGuid(0);
                previousSweptAt = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
                previousAgents = reader.GetInt32(2);
            }
        }

        int marked;
        await using (var offline = new NpgsqlCommand("""
            UPDATE "Endpoints" SET
              "LastSeenAt" = CASE WHEN "IsOnline" AND $2::timestamptz IS NOT NULL THEN GREATEST("LastSeenAt", $2) ELSE "LastSeenAt" END,
              "WatchdogLastSeenAt" = CASE WHEN "WatchdogOnline" AND $2::timestamptz IS NOT NULL THEN GREATEST("WatchdogLastSeenAt", $2) ELSE "WatchdogLastSeenAt" END,
              "IsOnline" = false, "WatchdogOnline" = false, "UpdatedAt" = $1
            WHERE "IsOnline" OR "WatchdogOnline"
            """, connection, transaction))
        {
            offline.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
            offline.Parameters.Add(new NpgsqlParameter { Value = (object?)previousSweptAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            marked = await offline.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var heartbeat = new NpgsqlCommand("""
            INSERT INTO "GatewayHeartbeats" ("Id", "BootId", "StartedAt", "SweptAt", "Agents", "Watchdogs", "PreviousBootId", "PreviousSweptAt", "PreviousAgents")
            VALUES (1, $1, $2, $2, 0, 0, $3, $4, $5)
            ON CONFLICT ("Id") DO UPDATE SET "BootId" = EXCLUDED."BootId", "StartedAt" = EXCLUDED."StartedAt", "SweptAt" = EXCLUDED."SweptAt",
              "Agents" = 0, "Watchdogs" = 0, "PreviousBootId" = EXCLUDED."PreviousBootId", "PreviousSweptAt" = EXCLUDED."PreviousSweptAt",
              "PreviousAgents" = EXCLUDED."PreviousAgents"
            """, connection, transaction))
        {
            heartbeat.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = bootId });
            heartbeat.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
            heartbeat.Parameters.Add(new NpgsqlParameter { Value = (object?)previousBoot ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            heartbeat.Parameters.Add(new NpgsqlParameter { Value = (object?)previousSweptAt ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            heartbeat.Parameters.Add(new NpgsqlParameter<int> { TypedValue = previousAgents });
            await heartbeat.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return marked;
    }

    /// <summary>
    /// Writes the heartbeat of this run on the given connection, which the gateway keeps for it alone, so a full pool never delays it.
    /// Returns false when another run took the row over.
    /// </summary>
    public static async Task<bool> WriteHeartbeatAsync(NpgsqlConnection connection, Guid bootId, DateTime sweptAt, int agents, int watchdogs,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE "GatewayHeartbeats" SET "SweptAt" = GREATEST("SweptAt", $2), "Agents" = $3, "Watchdogs" = $4 WHERE "Id" = 1 AND "BootId" = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = bootId });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = sweptAt });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = agents });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = watchdogs });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Opens the connection the heartbeat keeps for itself.</summary>
    public ValueTask<NpgsqlConnection> OpenHeartbeatConnectionAsync(CancellationToken cancellationToken) =>
        _dataSource.OpenConnectionAsync(cancellationToken);

    /// <summary>
    /// Reconciling (0.9.0): of the given connected agents (or watchdogs), the ones the database has offline, for example after the workers
    /// marked them offline while only the heartbeat could not be written.
    /// </summary>
    public async Task<List<Guid>> ReadConnectedButOfflineAsync(Guid[] endpointIds, AgentComponent component, CancellationToken cancellationToken)
    {
        if (endpointIds.Length == 0)
        {
            return [];
        }

        await using var command = _dataSource.CreateCommand(component == AgentComponent.Watchdog
            ? """SELECT "Id" FROM "Endpoints" WHERE "Id" = ANY($1) AND NOT "WatchdogOnline" """
            : """SELECT "Id" FROM "Endpoints" WHERE "Id" = ANY($1) AND NOT "IsOnline" """);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = endpointIds });
        return await ReadIdsAsync(command, cancellationToken);
    }

    /// <summary>
    /// Reconciling (0.9.0): endpoints the database has online without a connection of this gateway, for example after a disconnect that
    /// could not be written. One whose agent (or watchdog) connected at or after <paramref name="before"/> is left out: its session may have
    /// opened after the gateway took the list of its connections.
    /// </summary>
    public async Task<List<Guid>> ReadOnlineWithoutConnectionAsync(Guid[] connected, AgentComponent component, DateTime before,
        CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(component == AgentComponent.Watchdog
            ? """
              SELECT "Id" FROM "Endpoints"
              WHERE "WatchdogOnline" AND NOT ("Id" = ANY($1)) AND ("WatchdogLastSeenAt" IS NULL OR "WatchdogLastSeenAt" < $2)
              """
            : """
              SELECT "Id" FROM "Endpoints"
              WHERE "IsOnline" AND NOT ("Id" = ANY($1)) AND ("LastSeenAt" IS NULL OR "LastSeenAt" < $2)
              """);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = connected });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = before });
        return await ReadIdsAsync(command, cancellationToken);
    }

    /// <summary>Sets the agent (or watchdog) of one endpoint online again without touching its last seen (reconciling).</summary>
    public async Task SetOnlineAsync(Guid endpointId, AgentComponent component, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(component == AgentComponent.Watchdog
            ? """UPDATE "Endpoints" SET "WatchdogOnline" = true, "UpdatedAt" = $2 WHERE "Id" = $1 AND NOT "WatchdogOnline" """
            : """UPDATE "Endpoints" SET "IsOnline" = true, "UpdatedAt" = $2 WHERE "Id" = $1 AND NOT "IsOnline" """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Sets the agent (or watchdog) of one endpoint offline, keeping the last seen it has (reconciling).</summary>
    public async Task SetOfflineAsync(Guid endpointId, AgentComponent component, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(component == AgentComponent.Watchdog
            ? """UPDATE "Endpoints" SET "WatchdogOnline" = false, "UpdatedAt" = $2 WHERE "Id" = $1 AND "WatchdogOnline" """
            : """UPDATE "Endpoints" SET "IsOnline" = false, "UpdatedAt" = $2 WHERE "Id" = $1 AND "IsOnline" """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<Guid>> ReadIdsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    /// <summary>
    /// Marks the endpoint online with the facts from Hello, records a Connected event and reads what the session needs.
    /// Returns null when the endpoint no longer exists.
    /// </summary>
    public async Task<SessionStart?> OpenSessionAsync(Guid endpointId, Hello hello, ulong agentConfigVersion, string remoteAddress,
        DateTime now, CancellationToken cancellationToken, string? publicIpAddress = null, bool recordEvent = true)
    {
        var os = hello.Os ?? new OsInfo();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Guid clientId;
        EndpointTier tier;
        UpdateRing ring;
        await using (var update = new NpgsqlCommand("""
            UPDATE "Endpoints" e SET
              "IsOnline" = true, "LastSeenAt" = @now, "AgentVersion" = @agentVersion, "Hostname" = @hostname,
              "OsPlatform" = @osPlatform, "OsName" = @osName, "OsVersion" = @osVersion, "Architecture" = @architecture,
              "ReportedClass" = @reportedClass, "UpdatedAt" = @now,
              -- Above the version the database knows after a restore: the workers then ask for a new configuration (0.9.1).
              "AppliedConfigVersion" = GREATEST("AppliedConfigVersion", @configVersion),
              "PublicIpAddress" = COALESCE(@publicIp, "PublicIpAddress"),
              "PublicIpSeenAt" = CASE WHEN @publicIp IS NULL THEN "PublicIpSeenAt" ELSE @now END
            WHERE "Id" = @id
            RETURNING "ClientId", "Tier",
            """ + " " + EffectiveRingSql, connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter<Guid>("id", endpointId));
            update.Parameters.Add(new NpgsqlParameter<DateTime>("now", now));
            update.Parameters.Add(new NpgsqlParameter<string>("agentVersion", DbText.Name(hello.AgentVersion, 50)));
            update.Parameters.Add(new NpgsqlParameter<long>("configVersion", DbText.ClampToLong(agentConfigVersion)));
            update.Parameters.Add(new NpgsqlParameter("publicIp", NpgsqlDbType.Varchar) { Value = (object?)publicIpAddress ?? DBNull.Value });
            AddEndpointFacts(update, hello.Hostname, os);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            clientId = reader.GetGuid(0);
            tier = Enum.Parse<EndpointTier>(reader.GetString(1));
            ring = ParseRing(reader.GetString(2));
        }

        await using var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("""
                    INSERT INTO "EndpointEvents" ("ClientId", "EndpointId", "Kind", "Detail", "Time") VALUES ($1, $2, 'Connected', $3, $4)
                    """)
                {
                    Parameters =
                    {
                        new NpgsqlParameter<Guid> { TypedValue = clientId },
                        new NpgsqlParameter<Guid> { TypedValue = endpointId },
                        new NpgsqlParameter<string> { TypedValue = DbText.Clean($"Connected from {remoteAddress}, agent {hello.AgentVersion}.", 1000) },
                        new NpgsqlParameter<DateTime> { TypedValue = now }
                    }
                },
                new NpgsqlBatchCommand("""
                    SELECT "Version", "Payload", "Signature", "KeyId" FROM "EndpointConfigs" WHERE "EndpointId" = $1 AND "Version" > $2
                    """)
                {
                    Parameters =
                    {
                        new NpgsqlParameter<Guid> { TypedValue = endpointId },
                        new NpgsqlParameter<long> { TypedValue = DbText.ClampToLong(agentConfigVersion) }
                    }
                },
                new NpgsqlBatchCommand("""SELECT "Hash" FROM "InventorySnapshots" WHERE "EndpointId" = $1""")
                {
                    Parameters = { new NpgsqlParameter<Guid> { TypedValue = endpointId } }
                }
            }
        };

        if (!recordEvent)
        {
            batch.BatchCommands.RemoveAt(0);
        }

        StoredConfig? config = null;
        string? inventoryHash = null;
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            // The INSERT returns no result set, so the reader starts on the configuration query.
            if (await reader.ReadAsync(cancellationToken))
            {
                config = new StoredConfig(endpointId, reader.GetInt64(0), reader.GetFieldValue<byte[]>(1), reader.GetFieldValue<byte[]>(2),
                    reader.GetString(3), tier);
            }

            await reader.NextResultAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                inventoryHash = reader.GetString(0);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new SessionStart(clientId, tier, config, inventoryHash, ring);
    }

    /// <summary>Marks one endpoint offline and records a Disconnected event.</summary>
    public async Task MarkOfflineAsync(Guid endpointId, DateTime lastSeen, string detail, DateTime now, CancellationToken cancellationToken,
        bool recordEvent = true)
    {
        await using var batch = _dataSource.CreateBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand("""
            UPDATE "Endpoints" SET "IsOnline" = false, "LastSeenAt" = GREATEST("LastSeenAt", $2), "UpdatedAt" = $3 WHERE "Id" = $1
            """)
        {
            Parameters =
            {
                new NpgsqlParameter<Guid> { TypedValue = endpointId },
                new NpgsqlParameter<DateTime> { TypedValue = lastSeen },
                new NpgsqlParameter<DateTime> { TypedValue = now }
            }
        });
        if (recordEvent)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand("""
                INSERT INTO "EndpointEvents" ("ClientId", "EndpointId", "Kind", "Detail", "Time")
                SELECT "ClientId", "Id", 'Disconnected', $2, $3 FROM "Endpoints" WHERE "Id" = $1
                """)
            {
                Parameters =
                {
                    new NpgsqlParameter<Guid> { TypedValue = endpointId },
                    new NpgsqlParameter<string> { TypedValue = DbText.Clean(detail, 1000) },
                    new NpgsqlParameter<DateTime> { TypedValue = now }
                }
            });
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records that an endpoint reached what is stored for one endpoint in a day, so what is missing has a reason.</summary>
    public async Task RecordStorageLimitAsync(Guid endpointId, Guid clientId, string kind, long limit, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            INSERT INTO "AuditEntries" ("Time", "ClientId", "ActorType", "ActorId", "ActorName", "Action", "TargetType", "TargetId", "DetailsJson")
            VALUES ($1, $2, 'System', 'fleeto-gateway', 'fleeto-gateway', $3, 'Endpoint', $4, jsonb_build_object('kind', $5::text, 'dailyLimit', $6::bigint))
            """);
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = clientId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Core.Interfaces.AuditActions.EndpointStorageLimit });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = endpointId.ToString() });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = kind });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = limit });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Marks many endpoints offline in one round trip, each with the time of its last message (gateway shutdown).</summary>
    public async Task MarkOfflineAsync(Guid[] endpointIds, DateTime[] lastSeen, string detail, DateTime now, CancellationToken cancellationToken)
    {
        if (endpointIds.Length == 0)
        {
            return;
        }

        await using var batch = _dataSource.CreateBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand("""
            UPDATE "Endpoints" AS e SET "IsOnline" = false, "LastSeenAt" = GREATEST(e."LastSeenAt", u.t), "UpdatedAt" = $3
            FROM unnest($1::uuid[], $2::timestamptz[]) AS u(id, t)
            WHERE e."Id" = u.id
            """)
        {
            Parameters =
            {
                new NpgsqlParameter<Guid[]> { TypedValue = endpointIds },
                new NpgsqlParameter<DateTime[]> { TypedValue = lastSeen },
                new NpgsqlParameter<DateTime> { TypedValue = now }
            }
        });
        batch.BatchCommands.Add(new NpgsqlBatchCommand("""
            INSERT INTO "EndpointEvents" ("ClientId", "EndpointId", "Kind", "Detail", "Time")
            SELECT "ClientId", "Id", 'Disconnected', $2, $3 FROM "Endpoints" WHERE "Id" = ANY($1)
            """)
        {
            Parameters =
            {
                new NpgsqlParameter<Guid[]> { TypedValue = endpointIds },
                new NpgsqlParameter<string> { TypedValue = DbText.Clean(detail, 1000) },
                new NpgsqlParameter<DateTime> { TypedValue = now }
            }
        });
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records an endpoint event, taking ClientId from the endpoint row. No-op when the endpoint is gone.</summary>
    public async Task InsertEventAsync(Guid endpointId, EndpointEventKind kind, string detail, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            INSERT INTO "EndpointEvents" ("ClientId", "EndpointId", "Kind", "Detail", "Time")
            SELECT "ClientId", "Id", $2, $3, $4 FROM "Endpoints" WHERE "Id" = $1
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = kind.ToString() });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(detail, 1000) });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Stores a result batch exactly once: the batch row and the results commit together, so a batch is either fully
    /// stored or not at all, and a resent sequence writes nothing. Results use server ingest time for ordering.
    /// </summary>
    public async Task<(IngestOutcome Outcome, int Stored)> IngestAsync(Guid endpointId, Guid clientId, CheckResultBatch batch, DateTime now,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var insertBatch = new NpgsqlCommand("""
            INSERT INTO "IngestBatches" ("EndpointId", "Sequence", "ClientId", "ReceivedAt") VALUES ($1, $2, $3, $4)
            ON CONFLICT DO NOTHING RETURNING 1
            """, connection, transaction))
        {
            insertBatch.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
            insertBatch.Parameters.Add(new NpgsqlParameter<long> { TypedValue = (long)batch.Sequence });
            insertBatch.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = clientId });
            insertBatch.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
            if (await insertBatch.ExecuteScalarAsync(cancellationToken) is null)
            {
                return (IngestOutcome.Duplicate, 0);
            }
        }

        var stored = 0;
        if (batch.Results.Count > 0)
        {
            await using var importer = await connection.BeginBinaryImportAsync("""
                COPY "CheckResults" ("Time", "ClientId", "EndpointId", "CheckDefinitionId", "Target", "AgentTime", "Value", "Detail", "Error", "ConfigVersion",
                  "ProcessesJson", "Output", "ErrorOutput", "OutputBytes", "OutputLimitBytes")
                FROM STDIN (FORMAT BINARY)
                """, cancellationToken);
            foreach (var result in batch.Results)
            {
                if (!Guid.TryParse(result.CheckId, out var checkId))
                {
                    continue;
                }

                var agentTime = result.CollectedAt is null ? now : SafeToDateTime(result.CollectedAt, now);
                await importer.StartRowAsync(cancellationToken);
                await importer.WriteAsync(now, NpgsqlDbType.TimestampTz, cancellationToken);
                await importer.WriteAsync(clientId, NpgsqlDbType.Uuid, cancellationToken);
                await importer.WriteAsync(endpointId, NpgsqlDbType.Uuid, cancellationToken);
                await importer.WriteAsync(checkId, NpgsqlDbType.Uuid, cancellationToken);
                await importer.WriteAsync(DbText.Name(result.Target, 256), NpgsqlDbType.Varchar, cancellationToken);
                await importer.WriteAsync(agentTime, NpgsqlDbType.TimestampTz, cancellationToken);
                await importer.WriteAsync(result.Value, NpgsqlDbType.Double, cancellationToken);
                await importer.WriteAsync(DbText.Clean(result.Detail, 1000), NpgsqlDbType.Varchar, cancellationToken);
                await importer.WriteAsync(DbText.Clean(result.Error, 1000), NpgsqlDbType.Varchar, cancellationToken);
                await importer.WriteAsync(DbText.ClampToLong(result.ConfigVersion), NpgsqlDbType.Bigint, cancellationToken);
                if (ProcessesJson(result) is { } processes)
                {
                    await importer.WriteAsync(processes, NpgsqlDbType.Jsonb, cancellationToken);
                }
                else
                {
                    await importer.WriteNullAsync(cancellationToken);
                }

                await WriteScriptOutputAsync(importer, result.ScriptOutput, cancellationToken);
                stored++;
            }

            await importer.CompleteAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return (IngestOutcome.Stored, stored);
    }

    /// <summary>
    /// The script output of a result (0.9.0), bounded to the largest output limit. Output the agent left out because it did not change
    /// stays null with its size, so the web finds it in an earlier result; a result without script output (another check type or an
    /// agent older than 0.9.0) is null in all four columns. The check type is not known here; web shows output only for script checks.
    /// </summary>
    private static async Task WriteScriptOutputAsync(NpgsqlBinaryImporter importer, Protocol.Agent.V1.ScriptOutput? output,
        CancellationToken cancellationToken)
    {
        if (output is null)
        {
            for (var i = 0; i < 4; i++)
            {
                await importer.WriteNullAsync(cancellationToken);
            }

            return;
        }

        if (output.Unchanged)
        {
            await importer.WriteNullAsync(cancellationToken);
            await importer.WriteNullAsync(cancellationToken);
        }
        else
        {
            var stdout = DbText.Clean(output.Stdout, MaxOutputChars);
            await importer.WriteAsync(stdout, NpgsqlDbType.Text, cancellationToken);
            await importer.WriteAsync(DbText.Clean(output.Stderr, Math.Max(0, MaxOutputChars - stdout.Length)), NpgsqlDbType.Text, cancellationToken);
        }

        await importer.WriteAsync(DbText.ClampToLong(output.TotalBytes), NpgsqlDbType.Bigint, cancellationToken);
        await importer.WriteAsync(DbText.ClampToInt(Math.Min(output.LimitBytes, (ulong)ScriptOutputRules.MaxLimitKb * 1024)), NpgsqlDbType.Integer,
            cancellationToken);
    }

    /// <summary>The most characters of script output stored per result: the largest output limit, which bounds its bytes.</summary>
    private const int MaxOutputChars = ScriptOutputRules.MaxLimitKb * 1024;

    /// <summary>
    /// The process list of a result, bounded and cleaned (0.6.0): at most <see cref="ProcessListRules.MaxProcesses"/> processes, CPU
    /// within 0 to 100 percent. The check type is not known here; the workers use a list only for CPU and memory usage checks.
    /// </summary>
    internal static string? ProcessesJson(Protocol.Agent.V1.CheckResult result) =>
        ProcessListRules.Serialize(result.Processes
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .Take(ProcessListRules.MaxProcesses)
            .Select(p => new ProcessEntry(
                p.Pid > int.MaxValue ? int.MaxValue : (int)p.Pid,
                DbText.Clean(p.Name, ProcessListRules.MaxNameLength),
                DbText.Clean(p.User, ProcessListRules.MaxUserLength),
                double.IsFinite(p.CpuPercent) && p.CpuPercent > 0 ? Math.Min(Math.Round(p.CpuPercent, 1), 100) : null,
                DbText.ClampToLong(p.MemoryBytes)))
            .ToList());

    /// <summary>Stores the latest inventory (one row per endpoint) and copies the OS facts to the endpoint.</summary>
    public async Task SaveInventoryAsync(Guid endpointId, Guid clientId, InventoryReport report, DateTime now, CancellationToken cancellationToken)
    {
        var inventory = report.Inventory ?? new Inventory();
        var os = inventory.Os ?? new OsInfo();

        await using var batch = _dataSource.CreateBatch();
        var upsert = new NpgsqlBatchCommand("""
            INSERT INTO "InventorySnapshots" ("EndpointId", "ClientId", "ReceivedAt", "Hash", "Manufacturer", "Model", "SerialNumber",
              "CpuModel", "CpuCores", "CpuLogicalProcessors", "MemoryTotalBytes", "BootTime", "Domain", "LoggedOnUser",
              "DisksJson", "NetworkInterfacesJson", "SoftwareJson", "ServicesJson", "Action1AgentId", "Desktop",
              "WindowsUpdate", "PackageInfoJson", "TimeZone", "DistributionUpdates")
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15::jsonb, $16::jsonb, $17::jsonb, $18::jsonb, $19, $20, $21,
                    $22::jsonb, $23, $24)
            ON CONFLICT ("EndpointId") DO UPDATE SET
              "ReceivedAt" = EXCLUDED."ReceivedAt", "Hash" = EXCLUDED."Hash", "Manufacturer" = EXCLUDED."Manufacturer",
              "Model" = EXCLUDED."Model", "SerialNumber" = EXCLUDED."SerialNumber", "CpuModel" = EXCLUDED."CpuModel",
              "CpuCores" = EXCLUDED."CpuCores", "CpuLogicalProcessors" = EXCLUDED."CpuLogicalProcessors",
              "MemoryTotalBytes" = EXCLUDED."MemoryTotalBytes", "BootTime" = EXCLUDED."BootTime", "Domain" = EXCLUDED."Domain",
              "LoggedOnUser" = EXCLUDED."LoggedOnUser", "DisksJson" = EXCLUDED."DisksJson",
              "NetworkInterfacesJson" = EXCLUDED."NetworkInterfacesJson", "SoftwareJson" = EXCLUDED."SoftwareJson",
              "ServicesJson" = EXCLUDED."ServicesJson", "Action1AgentId" = EXCLUDED."Action1AgentId", "Desktop" = EXCLUDED."Desktop",
              "WindowsUpdate" = EXCLUDED."WindowsUpdate", "PackageInfoJson" = EXCLUDED."PackageInfoJson",
              "TimeZone" = EXCLUDED."TimeZone", "DistributionUpdates" = EXCLUDED."DistributionUpdates"
            """);
        upsert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
        upsert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = clientId });
        upsert.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(report.Hash, 64) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(inventory.Manufacturer, 200) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(inventory.Model, 200) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(inventory.SerialNumber, 200) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(inventory.CpuModel, 200) });
        upsert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = DbText.ClampToInt(inventory.CpuCores) });
        upsert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = DbText.ClampToInt(inventory.CpuLogicalProcessors) });
        upsert.Parameters.Add(new NpgsqlParameter<long> { TypedValue = DbText.ClampToLong(inventory.MemoryTotalBytes) });
        upsert.Parameters.Add(new NpgsqlParameter("", NpgsqlDbType.TimestampTz)
        {
            Value = inventory.BootTime is null ? DBNull.Value : SafeToDateTime(inventory.BootTime, now)
        });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(inventory.Domain, 255) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Clean(inventory.LoggedOnUser, 255) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DisksJson(inventory) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = NetworkJson(inventory) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = SoftwareJson(inventory) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ServicesJson(inventory) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Action1AgentId(inventory.Action1AgentId) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = RemoteSessionRules.NormalizeDesktop(inventory.Desktop) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = WindowsUpdateRules.NormalizeState(inventory.WindowsUpdate) });
        upsert.Parameters.Add(new NpgsqlParameter("", NpgsqlDbType.Text) { Value = (object?)PackageInfoJson(inventory, now) ?? DBNull.Value });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = PatchRounds.NormalizeTimeZone(inventory.TimeZone) });
        upsert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = PatchRounds.NormalizeDistributionState(inventory.DistributionUpdates) });
        batch.BatchCommands.Add(upsert);

        // Batch commands take positional parameters only.
        var update = new NpgsqlBatchCommand("""
            UPDATE "Endpoints" SET "Hostname" = $3, "OsPlatform" = $4, "OsName" = $5, "OsVersion" = $6,
              "Architecture" = $7, "ReportedClass" = $8, "UpdatedAt" = $2
            WHERE "Id" = $1
            """);
        update.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
        update.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Name(inventory.Hostname, 255) });
        update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Name(os.Platform, 20) });
        update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Name(os.Name, 200) });
        update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Name(os.Version, 100) });
        update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = DbText.Name(os.Architecture, 20) });
        update.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ReportedClass(os) });
        batch.BatchCommands.Add(update);

        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The endpoint's signed configuration and stored tier, or null when there is none.</summary>
    public async Task<StoredConfig?> ReadConfigAsync(Guid endpointId, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            SELECT c."Version", c."Payload", c."Signature", c."KeyId", e."Tier"
            FROM "EndpointConfigs" c JOIN "Endpoints" e ON e."Id" = c."EndpointId"
            WHERE c."EndpointId" = $1
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new StoredConfig(endpointId, reader.GetInt64(0), reader.GetFieldValue<byte[]>(1), reader.GetFieldValue<byte[]>(2),
            reader.GetString(3), Enum.Parse<EndpointTier>(reader.GetString(4)));
    }

    /// <summary>Configuration versions of many endpoints (catch-up after a lost notification).</summary>
    public async Task<Dictionary<Guid, long>> ReadConfigVersionsAsync(Guid[] endpointIds, CancellationToken cancellationToken)
    {
        var versions = new Dictionary<Guid, long>(endpointIds.Length);
        await using var command = _dataSource.CreateCommand("""
            SELECT "EndpointId", "Version" FROM "EndpointConfigs" WHERE "EndpointId" = ANY($1)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = endpointIds });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            versions[reader.GetGuid(0)] = reader.GetInt64(1);
        }

        return versions;
    }

    /// <summary>Stored tiers of many endpoints. Missing ids were deleted.</summary>
    public async Task<Dictionary<Guid, EndpointTier>> ReadTiersAsync(Guid[] endpointIds, CancellationToken cancellationToken)
    {
        var tiers = new Dictionary<Guid, EndpointTier>(endpointIds.Length);
        await using var command = _dataSource.CreateCommand("""
            SELECT "Id", "Tier" FROM "Endpoints" WHERE "Id" = ANY($1)
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = endpointIds });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tiers[reader.GetGuid(0)] = Enum.Parse<EndpointTier>(reader.GetString(1));
        }

        return tiers;
    }

    /// <summary>
    /// Check run requests that may be delivered now: not delivered or closed, not expired, and a requested reset already
    /// applied by the workers (so the new result cannot be overwritten by the reset).
    /// </summary>
    public async Task<List<DeliverableRunRequest>> ReadDeliverableRunRequestsAsync(Guid[] endpointIds, DateTime now,
        CancellationToken cancellationToken)
    {
        var requests = new List<DeliverableRunRequest>();
        if (endpointIds.Length == 0)
        {
            return requests;
        }

        await using var command = _dataSource.CreateCommand("""
            SELECT "Id", "EndpointId", "CheckDefinitionId" FROM "CheckRunRequests"
            WHERE "EndpointId" = ANY($1) AND "DeliveredAt" IS NULL AND "Outcome" IS NULL AND "ExpiresAt" > $2
              AND (NOT "Reset" OR "ResetAppliedAt" IS NOT NULL)
            ORDER BY "RequestedAt"
            LIMIT 1000
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = endpointIds });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            requests.Add(new DeliverableRunRequest(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
        }

        return requests;
    }

    /// <summary>The endpoint of a check run request, or null when it does not exist.</summary>
    public async Task<Guid?> ReadRunRequestEndpointAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""SELECT "EndpointId" FROM "CheckRunRequests" WHERE "Id" = $1""");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = requestId });
        return await command.ExecuteScalarAsync(cancellationToken) is Guid endpointId ? endpointId : null;
    }

    /// <summary>Marks a run request delivered. Returns false when it was delivered or closed before, so it is sent once.</summary>
    public async Task<bool> MarkRunRequestDeliveredAsync(Guid requestId, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            UPDATE "CheckRunRequests" SET "DeliveredAt" = $2
            WHERE "Id" = $1 AND "DeliveredAt" IS NULL AND "Outcome" IS NULL AND "ExpiresAt" > $2
            RETURNING 1
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = requestId });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>Records the configuration version the agent confirmed. Never moves backwards.</summary>
    public async Task UpdateAppliedConfigVersionAsync(Guid endpointId, long version, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            UPDATE "Endpoints" SET "AppliedConfigVersion" = $2, "UpdatedAt" = $3 WHERE "Id" = $1 AND "AppliedConfigVersion" < $2
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = endpointId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = version });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>True when the database answers within a few seconds.</summary>
    public async Task<bool> PingAsync(CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("SELECT 1");
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static void AddEndpointFacts(NpgsqlCommand command, string hostname, OsInfo os)
    {
        command.Parameters.Add(new NpgsqlParameter<string>("hostname", DbText.Name(hostname, 255)));
        command.Parameters.Add(new NpgsqlParameter<string>("osPlatform", DbText.Name(os.Platform, 20)));
        command.Parameters.Add(new NpgsqlParameter<string>("osName", DbText.Name(os.Name, 200)));
        command.Parameters.Add(new NpgsqlParameter<string>("osVersion", DbText.Name(os.Version, 100)));
        command.Parameters.Add(new NpgsqlParameter<string>("architecture", DbText.Name(os.Architecture, 20)));
        command.Parameters.Add(new NpgsqlParameter<string>("reportedClass", ReportedClass(os)));
    }

    private static string ReportedClass(OsInfo os) => (os.IsServer ? EndpointClass.Server : EndpointClass.Workstation).ToString();

    private static DateTime SafeToDateTime(Google.Protobuf.WellKnownTypes.Timestamp timestamp, DateTime fallback)
    {
        try
        {
            return timestamp.ToDateTime();
        }
        catch (InvalidOperationException)
        {
            return fallback;
        }
        catch (ArgumentOutOfRangeException)
        {
            return fallback;
        }
    }

    private static string DisksJson(Inventory inventory) => WriteArray(inventory.Disks, static (writer, disk) =>
    {
        writer.WriteString("mount", DbText.Clean(disk.Mount, MaxJsonString));
        writer.WriteString("filesystem", DbText.Clean(disk.Filesystem, MaxJsonString));
        writer.WriteNumber("totalBytes", disk.TotalBytes);
        writer.WriteNumber("freeBytes", disk.FreeBytes);
    });

    private static string NetworkJson(Inventory inventory) => WriteArray(inventory.NetworkInterfaces, static (writer, nic) =>
    {
        writer.WriteString("name", DbText.Clean(nic.Name, MaxJsonString));
        writer.WriteString("macAddress", DbText.Clean(nic.MacAddress, MaxJsonString));
        writer.WriteStartArray("ipAddresses");
        foreach (var address in nic.IpAddresses)
        {
            writer.WriteStringValue(DbText.Clean(address, 100));
        }

        writer.WriteEndArray();
    });

    private static string SoftwareJson(Inventory inventory) => WriteArray(inventory.Software.Take(PackageInventory.MaxSoftware), static (writer, item) =>
    {
        writer.WriteString("name", DbText.Clean(item.Name, MaxJsonString));
        writer.WriteString("version", DbText.Clean(item.Version, MaxJsonString));
        writer.WriteString("publisher", DbText.Clean(item.Publisher, MaxJsonString));
        writer.WriteString("installDate", DbText.Clean(item.InstallDate, MaxJsonString));
        // What vulnerability matching needs (0.8.0), only when the agent reported it, so the list of a Windows endpoint stays as small.
        WriteIfAny(writer, "sourceName", DbText.Clean(item.SourceName, PackageInventory.MaxText));
        WriteIfAny(writer, "sourceVersion", DbText.Clean(item.SourceVersion, PackageInventory.MaxText));
        if (item.Epoch > 0)
        {
            writer.WriteNumber("epoch", item.Epoch > int.MaxValue ? int.MaxValue : (int)item.Epoch);
        }

        WriteIfAny(writer, "architecture", DbText.Clean(item.Architecture, 30));
        WriteIfAny(writer, "origin", DbText.Clean(item.Origin, PackageInventory.MaxText));
        WriteIfAny(writer, "moduleStream", DbText.Clean(item.ModuleStream, PackageInventory.MaxText));
    });

    private static void WriteIfAny(Utf8JsonWriter writer, string name, string value)
    {
        if (value.Length > 0)
        {
            writer.WriteString(name, value);
        }
    }

    /// <summary>The distribution and its package manager (0.8.0), bounded and cleaned, or null when the agent did not report them.</summary>
    internal static string? PackageInfoJson(Inventory inventory, DateTime now)
    {
        if (inventory.Packages is not { } info)
        {
            return null;
        }

        static IReadOnlyList<string> List(IEnumerable<string> values, int max, int length) =>
            values.Select(v => DbText.Clean(v, length).Trim()).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).Take(max).ToList();

        return PackageInventory.Serialize(new PackageState(
            DbText.Clean(info.DistributionId, 50),
            DbText.Clean(info.DistributionVersion, 50),
            DbText.Clean(info.DistributionVariant, 50) is { Length: > 0 } variant ? variant : null,
            DbText.Clean(info.DistributionVariantVersion, 50) is { Length: > 0 } variantVersion ? variantVersion : null,
            DbText.Clean(info.PackageManager, 10),
            List(info.UbuntuProServices, PackageInventory.MaxServices, 50),
            info.LivepatchActive,
            List(info.LivepatchFixes, PackageInventory.MaxFixes, 30),
            info.RestartRequired,
            DbText.Clean(info.PackageLists, 20) is { Length: > 0 } lists ? lists : null,
            info.PackageListsUpdatedAt is null ? null : SafeToDateTime(info.PackageListsUpdatedAt, now),
            info.ModuleStreams.Count == 0 ? null : List(info.ModuleStreams, PackageInventory.MaxModuleStreams, 100),
            info.PackagesUnreadable ? true : null));
    }

    /// <summary>
    /// The id of the Action1 agent, which Action1 uses as the endpoint id: a GUID, stored in lower case without braces as the
    /// agent reports it. Anything else is stored as no Action1 agent, so a made-up value is never matched or sent to Action1.
    /// Which client the id belongs to is decided by the workers, never by this report alone.
    /// </summary>
    private static string Action1AgentId(string value) =>
        Guid.TryParseExact(value.Trim().Trim('{', '}'), "D", out var id) ? id.ToString("D") : string.Empty;

    /// <summary>At most <see cref="MaxServices"/> services: a normal endpoint has a few hundred.</summary>
    private static string ServicesJson(Inventory inventory) => WriteArray(inventory.Services.Take(MaxServices), static (writer, item) =>
    {
        writer.WriteString("name", DbText.Clean(item.Name, 256));
        writer.WriteString("displayName", DbText.Clean(item.DisplayName, 256));
        writer.WriteString("startType", DbText.Clean(item.StartType, 30));
        writer.WriteString("state", DbText.Clean(item.State, 30));
    });

    private static string WriteArray<T>(IEnumerable<T> items, Action<Utf8JsonWriter, T> writeItem)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var item in items)
            {
                writer.WriteStartObject();
                writeItem(writer, item);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
