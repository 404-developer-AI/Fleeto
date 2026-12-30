namespace Fleeto.Infrastructure.Data;

/// <summary>
/// Moving an endpoint to another client (0.9.0, migration EndpointMoveToClient). <c>ClientId</c> is the tenant boundary and cannot change
/// on any table; this is the one exception, and it lives in one function, <c>fleeto_move_endpoint</c>, that only web may call:
/// <list type="bullet">
/// <item>It runs with the rights of the table owner. The trigger on "Endpoints" lets <c>ClientId</c> change only for the endpoint the
/// function is moving, and never for an application role itself, so no statement of a container can change it.</item>
/// <item>What the machine itself is and measured goes along (<see cref="MovedTables"/>). What was done for the old client is deleted
/// (<see cref="DeletedTables"/>): job output, remote sessions, alerts and the like never become readable for the new client.</item>
/// <item>Links and overrides that belong to the old client alone are deleted; those that name something global stay.</item>
/// <item>The composite foreign keys (EndpointId, ClientId) to "Endpoints" are deferrable for this, and checked before the function
/// returns. A table the function forgets therefore makes the move fail; it never leaves a row with the old client behind.</item>
/// <item>The endpoint is locked first, so nothing new can be written for it under the old client meanwhile: a writer that waited finds
/// its foreign key gone and reads the endpoint again.</item>
/// </list>
/// "CheckResults" is a compressed hypertable without foreign keys: the workers move its rows afterwards, a day at a time, for every
/// watermark this function writes (<see cref="ResultsWatermarkPrefix"/>).
/// </summary>
public static class EndpointMoveSql
{
    /// <summary>The setting that names the endpoint being moved, for the trigger. Local to the transaction.</summary>
    private const string MovingSetting = "fleeto.moving_endpoint";

    /// <summary>Name of the watermark that asks the workers to move the raw check results, followed by the endpoint id (N).</summary>
    public const string ResultsWatermarkPrefix = "endpoint-move:";

    /// <summary>Tables whose rows of the endpoint go along to the new client.</summary>
    public static readonly IReadOnlyList<string> MovedTables =
    [
        "AgentCertificates", "EndpointConfigs", "EndpointComponentStates", "EndpointEvents", "IngestBatches", "InventorySnapshots",
        "AgentUpdateRetries", "Action1AgentInstallStates",
        "CheckDefinitions", "CheckStates", "CheckResultsHourly", "CheckResultsDaily", "EndpointCheckOverrides", "EndpointMonitoringTemplates",
        "EndpointPolicies", "EndpointPatchPolicies", "EndpointAutomationTasks",
        "EndpointPatchStates", "EndpointMissingUpdates", "PatchScans", "PatchScanStatuses", "EndpointVulnerabilities", "EndpointVulnerabilitySummaries",
        "EndOfLifeReportRows", "StorageScans", "MaintenanceRecords", "Notes"
    ];

    /// <summary>Tables whose rows of the endpoint are deleted, in this order: work done for the old client, and requests still waiting.</summary>
    public static readonly IReadOnlyList<string> DeletedTables =
    [
        "AutomationTaskStepRetries", "AutomationTaskRunTargets", "PatchDeploymentTargets", "EndpointRestarts", "Jobs",
        "SignedTaskSteps", "SignedPatchRounds",
        "RemoteSessionClaims", "RemoteSessionActions", "RemoteSessionParticipants", "RemoteSessions", "AlertActivities", "Alerts",
        "CheckRunRequests", "PatchRequests", "PatchScanRequests", "StorageScanRequests", "EnrollmentTokens", "StatusComponentEndpoints"
    ];

    private static string Array(IEnumerable<string> tables) => "ARRAY[" + string.Join(", ", tables.Select(t => $"'{t}'")) + "]";

    public static readonly string Up = $$"""
        CREATE OR REPLACE FUNCTION fleeto_endpoint_client_id() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          -- MovedFromClientId too: an Action1 move trusts it (Action1Claims).
          IF (NEW."ClientId", NEW."MovedFromClientId") IS DISTINCT FROM (OLD."ClientId", OLD."MovedFromClientId")
             AND (current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers')
                  OR current_setting('{{MovingSetting}}', true) IS DISTINCT FROM OLD."Id"::text) THEN
            RAISE EXCEPTION 'ClientId of Endpoints cannot change' USING ERRCODE = 'integrity_constraint_violation';
          END IF;
          RETURN NEW;
        END $$;
        DROP TRIGGER "TR_Endpoints_ClientIdImmutable" ON "Endpoints";
        CREATE TRIGGER "TR_Endpoints_ClientIdImmutable" BEFORE UPDATE OF "ClientId", "MovedFromClientId" ON "Endpoints"
          FOR EACH ROW EXECUTE FUNCTION fleeto_endpoint_client_id();

        -- Only the catalog changes: the constraints stay validated and are still checked per statement everywhere else.
        DO $$
        DECLARE c record;
        BEGIN
          FOR c IN SELECT conname, conrelid::regclass AS child FROM pg_constraint
                   WHERE contype = 'f' AND confrelid = '"Endpoints"'::regclass AND array_length(conkey, 1) = 2 AND NOT condeferrable
          LOOP
            EXECUTE format('ALTER TABLE %s ALTER CONSTRAINT %I DEFERRABLE INITIALLY IMMEDIATE', c.child, c.conname);
          END LOOP;
        END $$;

        -- Returns NULL when the endpoint moved, or why it did not: nothing has changed then.
        CREATE OR REPLACE FUNCTION fleeto_move_endpoint(endpoint_id uuid, target_site uuid, keep_notes boolean, moved_at timestamptz) RETURNS text
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, pg_temp AS $$
        DECLARE
          endpoint "Endpoints"%ROWTYPE;
          old_client uuid;
          new_client uuid;
          name text;
        BEGIN
          SELECT * INTO endpoint FROM "Endpoints" WHERE "Id" = endpoint_id FOR UPDATE;
          IF NOT FOUND THEN RETURN 'endpoint'; END IF;
          SELECT "ClientId" INTO new_client FROM "Sites" WHERE "Id" = target_site FOR KEY SHARE;
          IF NOT FOUND THEN RETURN 'site'; END IF;
          old_client := endpoint."ClientId";
          IF old_client = new_client THEN RETURN 'same_client'; END IF;
          IF endpoint."ApprovalState" = 'Pending' THEN RETURN 'pending'; END IF;

          IF EXISTS (SELECT 1 FROM "PatchDeploymentTargets" WHERE "EndpointId" = endpoint_id AND "State" IN ('Pending', 'Running')) THEN
            RETURN 'deployment';
          END IF;
          IF EXISTS (SELECT 1 FROM "AutomationTaskRunTargets" WHERE "EndpointId" = endpoint_id AND "FinishedAt" IS NULL AND "State" <> 'Skipped')
             OR EXISTS (SELECT 1 FROM "AutomationTaskStepRetries" WHERE "EndpointId" = endpoint_id AND "FinishedAt" IS NULL) THEN
            RETURN 'task';
          END IF;
          IF EXISTS (SELECT 1 FROM "Jobs" WHERE "EndpointId" = endpoint_id AND "State" IN ('PendingSignature', 'Queued', 'Running')) THEN
            RETURN 'job';
          END IF;
          IF EXISTS (SELECT 1 FROM "RemoteSessionParticipants" WHERE "EndpointId" = endpoint_id AND "EndedAt" IS NULL
                     AND ("ConnectedAt" IS NOT NULL OR ("RevokedAt" IS NULL AND COALESCE("ValidUntil", "CreatedAt" + interval '1 minute') > moved_at))) THEN
            RETURN 'session';
          END IF;

          FOREACH name IN ARRAY {{Array(DeletedTables)}} LOOP
            EXECUTE format('DELETE FROM %I WHERE "EndpointId" = $1', name) USING endpoint_id;
          END LOOP;

          -- What belongs to the old client alone. An own check that runs a script of the old client goes with that script.
          DELETE FROM "EndpointPolicies" l USING "Policies" p WHERE l."EndpointId" = endpoint_id AND p."Id" = l."PolicyId" AND p."ClientId" IS NOT NULL;
          DELETE FROM "EndpointPatchPolicies" l USING "PatchPolicies" p
            WHERE l."EndpointId" = endpoint_id AND p."Id" = l."PatchPolicyId" AND p."ClientId" IS NOT NULL;
          DELETE FROM "EndpointMonitoringTemplates" l USING "MonitoringTemplates" t
            WHERE l."EndpointId" = endpoint_id AND t."Id" = l."MonitoringTemplateId" AND t."ClientId" IS NOT NULL;
          DELETE FROM "EndpointAutomationTasks" l USING "AutomationTasks" t
            WHERE l."EndpointId" = endpoint_id AND t."Id" = l."AutomationTaskId" AND t."ClientId" IS NOT NULL;
          DELETE FROM "CheckDefinitions" d USING "Scripts" s
            WHERE d."EndpointId" = endpoint_id AND d."Type" = 'Script' AND s."Id"::text = lower(d."ParametersJson" ->> 'script') AND s."ClientId" IS NOT NULL;
          FOREACH name IN ARRAY ARRAY['EndpointCheckOverrides', 'CheckStates', 'CheckResultsHourly', 'CheckResultsDaily'] LOOP
            EXECUTE format('DELETE FROM %I r USING "CheckDefinitions" d WHERE r."EndpointId" = $1 AND d."Id" = r."CheckDefinitionId"
                            AND d."EndpointId" IS NULL AND d."ClientId" IS NOT NULL', name) USING endpoint_id;
          END LOOP;

          -- Free text people wrote for the old client. A maintenance period that still runs goes along with the endpoint; one that ran out
          -- has no end written, only the end it was planned for.
          DELETE FROM "MaintenanceRecords" WHERE "EndpointId" = endpoint_id AND COALESCE("EndedAt", "EndsAt") <= moved_at;
          UPDATE "Endpoints" SET "MaintenanceStartedAt" = NULL, "MaintenanceEndsAt" = NULL, "MaintenanceStartedByUserId" = NULL,
            "MaintenanceStartedByName" = NULL, "MaintenanceReason" = NULL
            WHERE "Id" = endpoint_id AND "MaintenanceEndsAt" <= moved_at;
          IF NOT keep_notes THEN
            DELETE FROM "Notes" WHERE "EndpointId" = endpoint_id;
          END IF;

          -- A group that included this endpoint gave access to a machine of the old client. An exclude stays: without it the group would
          -- see more than before.
          DELETE FROM "UserGroupRules" WHERE "EndpointId" = endpoint_id AND "Kind" = 'Include';

          PERFORM set_config('{{MovingSetting}}', endpoint_id::text, true);
          SET CONSTRAINTS ALL DEFERRED;
          UPDATE "Endpoints" SET "ClientId" = new_client, "SiteId" = target_site, "MovedFromClientId" = old_client, "UpdatedAt" = moved_at
            WHERE "Id" = endpoint_id;
          PERFORM set_config('{{MovingSetting}}', '', true);
          FOREACH name IN ARRAY {{Array(MovedTables)}} LOOP
            EXECUTE format('UPDATE %I SET "ClientId" = $1 WHERE "EndpointId" = $2', name) USING new_client, endpoint_id;
          END LOOP;
          SET CONSTRAINTS ALL IMMEDIATE;

          UPDATE "EndOfLifeReportRows" SET "SiteId" = target_site WHERE "EndpointId" = endpoint_id;
          -- The automation of the old client no longer plans anything here.
          UPDATE "EndpointPatchStates" SET "AutomationId" = NULL, "ScheduledPolicyId" = NULL, "ScheduledSince" = NULL WHERE "EndpointId" = endpoint_id;

          INSERT INTO "WorkerWatermarks" ("Name", "Value", "UpdatedAt")
            VALUES ('{{ResultsWatermarkPrefix}}' || replace(endpoint_id::text, '-', ''), 0, moved_at)
            ON CONFLICT ("Name") DO UPDATE SET "Value" = "WorkerWatermarks"."Value" + 1, "UpdatedAt" = EXCLUDED."UpdatedAt";
          RETURN NULL;
        END $$;

        REVOKE ALL ON FUNCTION fleeto_move_endpoint(uuid, uuid, boolean, timestamptz) FROM PUBLIC;
        """;

    public const string Down = """
        DROP FUNCTION IF EXISTS fleeto_move_endpoint(uuid, uuid, boolean, timestamptz);
        DROP TRIGGER IF EXISTS "TR_Endpoints_ClientIdImmutable" ON "Endpoints";
        CREATE TRIGGER "TR_Endpoints_ClientIdImmutable" BEFORE UPDATE OF "ClientId" ON "Endpoints"
          FOR EACH ROW EXECUTE FUNCTION fleeto_client_id_immutable();
        DROP FUNCTION IF EXISTS fleeto_endpoint_client_id();
        """;
}
