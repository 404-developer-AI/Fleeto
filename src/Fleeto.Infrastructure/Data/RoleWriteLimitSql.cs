namespace Fleeto.Infrastructure.Data;

/// <summary>
/// What each container may write of the rows fleeto-signer decides on (security review of 0.9.0, migration RoleWriteLimits):
/// <list type="bullet">
/// <item>The workers change only the online state of an endpoint, never its class, site or tier; and nothing a user asked for in a
/// deployment by Fleeto.</item>
/// <item>A new job always waits for its signature; how a job ran is written by the gateway alone; when it was signed never changes.</item>
/// <item>A revoked certificate stays revoked. A planned restart and a request to run a step again each stand for one job.</item>
/// <item>The workers read the link of the Action1 agent from Action1; web can only clear it.</item>
/// <item>The workers and the signer write audit entries in their own name, with the time and the number of the database.</item>
/// <item>The workers write only the settings that are theirs (<see cref="Settings"/>).</item>
/// <item>The database stamps a signing request, so nobody chooses its place in the queue.</item>
/// </list>
/// The owner of the tables (migrations, foreign keys, <see cref="EndpointMoveSql"/>) is outside these rules. Expand/contract: the previous
/// release writes nothing these rules refuse; an installer link it pastes is left out.
/// </summary>
public static class RoleWriteLimitSql
{
    /// <summary>
    /// The settings the workers may write (migration WorkersAndFeeds): what they record themselves, taking away a request of web by emptying it,
    /// and the default schedule of the end-of-life report. Every other setting decides how the instance works and is written by web alone, so
    /// <b>a new setting the workers write has to be added here</b> (a test names every setting). When web first started with its own key is
    /// written once and never changes. The owner of the tables (migrations, fleeto-tool) is outside these rules.
    /// </summary>
    public const string Settings = """
        CREATE OR REPLACE FUNCTION fleeto_setting_writer() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
          setting text := CASE WHEN TG_OP = 'DELETE' THEN OLD."Key" ELSE NEW."Key" END;
        BEGIN
          IF current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers') THEN
            IF TG_OP = 'UPDATE' AND NEW."Key" IS DISTINCT FROM OLD."Key" THEN
              RAISE EXCEPTION 'A setting never gets another key' USING ERRCODE = 'insufficient_privilege';
            END IF;
            IF setting = 'auth.web-key-since' AND (current_user <> 'fleeto_web' OR TG_OP <> 'INSERT') THEN
              RAISE EXCEPTION 'setting %: written once, by web', setting USING ERRCODE = 'insufficient_privilege';
            END IF;
          END IF;
          IF current_user = 'fleeto_workers' AND (TG_OP = 'DELETE' OR NOT (
               setting IN ('license.last-state', 'license.latest-seen-time', 'license.grace-email-sent-on', 'instance-health.queries',
                           'status-pages.state', 'status-pages.update-announced-at')
               OR starts_with(setting, 'credentials.warned.')
               OR (TG_OP = 'INSERT' AND setting = 'end-of-life.schedule')
               OR (TG_OP = 'UPDATE' AND NEW."Value" = ''
                   AND (setting IN ('status-pages.key-renewal-asked-at', 'status-pages.host-left') OR starts_with(setting, 'status-pages.host-left:'))))) THEN
            RAISE EXCEPTION 'setting %: only web writes it', setting USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
        END $$;

        DROP TRIGGER IF EXISTS "TR_Settings_Writer" ON "Settings";
        CREATE TRIGGER "TR_Settings_Writer" BEFORE INSERT OR UPDATE OR DELETE ON "Settings" FOR EACH ROW EXECUTE FUNCTION fleeto_setting_writer();
        """;

    public const string SettingsDown = """
        DROP TRIGGER IF EXISTS "TR_Settings_Writer" ON "Settings";
        DROP FUNCTION IF EXISTS fleeto_setting_writer();
        """;

    public const string Up = """
        CREATE OR REPLACE FUNCTION fleeto_endpoint_gateway_columns() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
          workers_columns CONSTANT text[] := ARRAY[
            'ApprovalNotifiedAt', 'IsOnline', 'LastSeenAt', 'UpdatedAt', 'WatchdogLastSeenAt', 'WatchdogOnline'];
          gateway_columns CONSTANT text[] := ARRAY[
            'AgentVersion', 'AppliedConfigVersion', 'Architecture', 'DetectedClass', 'Hostname', 'IsOnline', 'LastSeenAt',
            'OsName', 'OsPlatform', 'OsVersion', 'PublicIpAddress', 'PublicIpSeenAt', 'ReportedClass', 'SignedInUsersAt',
            'SignedInUsersJson', 'UpdatedAt', 'WatchdogLastSeenAt', 'WatchdogOnline', 'WatchdogVersion'];
        BEGIN
          IF current_user = 'fleeto_gateway' THEN
            IF NEW."DetectedClass" IS DISTINCT FROM OLD."DetectedClass" THEN
              NEW."ReportedClass" := NEW."DetectedClass";
              NEW."DetectedClass" := OLD."DetectedClass";
            END IF;
            IF (to_jsonb(NEW) - gateway_columns) IS DISTINCT FROM (to_jsonb(OLD) - gateway_columns) THEN
              RAISE EXCEPTION 'endpoint %: the gateway can change only its online state and what the agent reports', OLD."Id"
                USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF current_user = 'fleeto_workers' THEN
            IF (to_jsonb(NEW) - workers_columns) IS DISTINCT FROM (to_jsonb(OLD) - workers_columns) THEN
              RAISE EXCEPTION 'endpoint %: the workers can change only its online state', OLD."Id"
                USING ERRCODE = 'insufficient_privilege';
            END IF;
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_signing_request_origin() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          -- The order of the queue and the age of a request are the word of the database, not of who asks.
          IF current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers') THEN
            NEW."CreatedAt" := now();
          END IF;
          IF NEW."Kind" IN ('AgentEnrollment', 'AgentRenewal', 'GatewayCertificate', 'AgentRecovery', 'WatchdogCertificate') THEN
            IF current_user IN ('fleeto_web', 'fleeto_workers', 'fleeto_signer') THEN
              RAISE EXCEPTION '% requests may only be created by the gateway', NEW."Kind" USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF NEW."Kind" = 'AgentConfig' THEN
            IF current_user IN ('fleeto_web', 'fleeto_gateway') THEN
              RAISE EXCEPTION 'AgentConfig requests may only be created by the workers or the signer' USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF NEW."Kind" = 'Job' THEN
            IF current_user IN ('fleeto_gateway', 'fleeto_signer') THEN
              RAISE EXCEPTION 'Job requests may only be created by web or the workers' USING ERRCODE = 'insufficient_privilege';
            ELSIF current_user = 'fleeto_workers' THEN
              -- Nested, not AND: only the workers' request may look at the job.
              IF NOT EXISTS (
                  SELECT 1 FROM "Jobs" j WHERE j."Id" = NEW."SubjectId" AND j."ClientId" = NEW."ClientId"
                    AND (j."Type" = 'Action1Agent' OR (j."Type" IN ('Script', 'Restart') AND j."TaskId" IS NOT NULL)
                         OR (j."Type" = 'Restart' AND EXISTS (SELECT 1 FROM "EndpointRestarts" e WHERE e."JobId" = j."Id" AND e."State" = 'Started'))
                         OR (j."Type" = 'PatchInstall' AND j."PatchDeploymentId" IS NOT NULL))
                    AND j."InitiatedByUserId" = '00000000-0000-0000-0000-000000000000' AND j."State" = 'PendingSignature') THEN
                RAISE EXCEPTION 'The workers may only request the signature of an automatic installation of the Action1 agent, of a round, of a planned restart or of a job of a task'
                  USING ERRCODE = 'insufficient_privilege';
              END IF;
            END IF;
          ELSIF NEW."Kind" IN ('RemoteSessionToken', 'AgentUninstall') THEN
            IF current_user IN ('fleeto_gateway', 'fleeto_workers', 'fleeto_signer') THEN
              RAISE EXCEPTION '% requests may only be created by web', NEW."Kind" USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF current_user IN ('fleeto_web', 'fleeto_workers', 'fleeto_signer', 'fleeto_gateway') THEN
            RAISE EXCEPTION 'Unknown signing request kind %', NEW."Kind" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_task_step_retry_origin() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF TG_OP = 'INSERT' THEN
            IF current_user IN ('fleeto_workers', 'fleeto_gateway', 'fleeto_signer') THEN
              RAISE EXCEPTION 'Only web asks to run a step again' USING ERRCODE = 'insufficient_privilege';
            ELSIF NEW."RequestedByUserId" = '00000000-0000-0000-0000-000000000000' OR NEW."JobId" IS NOT NULL OR NEW."HandledAt" IS NOT NULL
                OR NEW."FinishedAt" IS NOT NULL OR NEW."Reason" IS NOT NULL THEN
              RAISE EXCEPTION 'A step run again names a user and starts without a job' USING ERRCODE = 'insufficient_privilege';
            ELSIF NOT EXISTS (SELECT 1 FROM "AutomationTaskRunTargets" t WHERE t."RunId" = NEW."RunId" AND t."EndpointId" = NEW."EndpointId"
                                AND t."ClientId" = NEW."ClientId" AND t."AutomationTaskId" = NEW."AutomationTaskId")
                OR NOT EXISTS (SELECT 1 FROM "AutomationTaskSteps" s WHERE s."Id" = NEW."TaskStepId" AND s."AutomationTaskId" = NEW."AutomationTaskId") THEN
              RAISE EXCEPTION 'A step run again belongs to the task of its run' USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF (NEW."Id", NEW."RunId", NEW."EndpointId", NEW."ClientId", NEW."AutomationTaskId", NEW."TaskStepId", NEW."RequestedByUserId",
                 NEW."RequestedByName", NEW."RequestedAt")
                IS DISTINCT FROM
                (OLD."Id", OLD."RunId", OLD."EndpointId", OLD."ClientId", OLD."AutomationTaskId", OLD."TaskStepId", OLD."RequestedByUserId",
                 OLD."RequestedByName", OLD."RequestedAt")
              OR (OLD."JobId" IS NOT NULL AND NEW."JobId" IS NOT NULL AND NEW."JobId" <> OLD."JobId")
              OR (OLD."FinishedAt" IS NOT NULL AND NEW."FinishedAt" IS NULL) THEN
            RAISE EXCEPTION 'What was asked of a step run again cannot be changed' USING ERRCODE = 'insufficient_privilege';
          ELSIF OLD."JobId" IS NOT NULL AND NEW."JobId" IS NULL AND NEW."FinishedAt" IS NULL THEN
            -- One job per request: once its job is gone (also through the foreign key) the request is closed.
            NEW."FinishedAt" := now();
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_endpoint_restart_origin() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF TG_OP = 'INSERT' THEN
            IF current_user IN ('fleeto_workers', 'fleeto_gateway', 'fleeto_signer') THEN
              RAISE EXCEPTION 'Only web plans a restart' USING ERRCODE = 'insufficient_privilege';
            ELSIF current_user = 'fleeto_web' AND (NEW."RequestedByUserId" = '00000000-0000-0000-0000-000000000000' OR NEW."State" <> 'Planned'
                OR NEW."JobId" IS NOT NULL OR NEW."ClosedAt" IS NOT NULL) THEN
              RAISE EXCEPTION 'A planned restart names a user and starts without a job' USING ERRCODE = 'insufficient_privilege';
            END IF;
            RETURN NEW;
          END IF;
          IF (NEW."Id", NEW."ClientId", NEW."EndpointId", NEW."DueAt", NEW."RequestedByUserId", NEW."RequestedByName", NEW."RequestedAt")
             IS DISTINCT FROM
             (OLD."Id", OLD."ClientId", OLD."EndpointId", OLD."DueAt", OLD."RequestedByUserId", OLD."RequestedByName", OLD."RequestedAt")
             OR (OLD."ClosedAt" IS NOT NULL AND (NEW."ClosedAt", NEW."State") IS DISTINCT FROM (OLD."ClosedAt", OLD."State"))
             OR (NEW."JobId" IS NOT NULL AND NEW."JobId" IS DISTINCT FROM OLD."JobId" AND NOT (OLD."State" = 'Planned' AND NEW."State" = 'Started')) THEN
            RAISE EXCEPTION 'What was planned of a restart cannot be changed' USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF current_user = 'fleeto_web' AND (NEW."State" <> 'Cancelled' OR OLD."State" NOT IN ('Planned', 'Failed')
              OR NEW."JobId" IS DISTINCT FROM OLD."JobId") THEN
            RAISE EXCEPTION 'Web only cancels a planned restart or dismisses a failed one' USING ERRCODE = 'insufficient_privilege';
          ELSIF current_user = 'fleeto_workers' AND NEW."State" IS DISTINCT FROM OLD."State" AND NOT (
              (OLD."State" = 'Planned' AND NEW."State" IN ('Started', 'Failed'))
              OR (OLD."State" = 'Started' AND NEW."State" IN ('Completed', 'Failed', 'Cancelled'))) THEN
            RAISE EXCEPTION 'The workers only start a planned restart and record how it ended' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_agent_uninstall_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF NEW."ClientId" IS DISTINCT FROM OLD."ClientId" OR NEW."EndpointId" IS DISTINCT FROM OLD."EndpointId"
             OR NEW."Fingerprints" IS DISTINCT FROM OLD."Fingerprints" OR NEW."RequestedByUserId" IS DISTINCT FROM OLD."RequestedByUserId"
             OR (NEW."RequestedByName", NEW."Hostname", NEW."ClientCode") IS DISTINCT FROM (OLD."RequestedByName", OLD."Hostname", OLD."ClientCode")
             OR NEW."RequestedAt" IS DISTINCT FROM OLD."RequestedAt" OR NEW."ExpiresAt" IS DISTINCT FROM OLD."ExpiresAt"
             OR (OLD."SignedAt" IS NOT NULL AND (NEW."Payload" IS DISTINCT FROM OLD."Payload" OR NEW."Signature" IS DISTINCT FROM OLD."Signature"
                 OR NEW."SigningKeyId" IS DISTINCT FROM OLD."SigningKeyId" OR NEW."SignedAt" IS DISTINCT FROM OLD."SignedAt"))
             OR (current_user = 'fleeto_gateway' AND (NEW."Payload" IS DISTINCT FROM OLD."Payload" OR NEW."Signature" IS DISTINCT FROM OLD."Signature"
                 OR NEW."SignedAt" IS DISTINCT FROM OLD."SignedAt" OR NEW."RefusalReason" IS DISTINCT FROM OLD."RefusalReason")) THEN
            RAISE EXCEPTION 'An uninstall request cannot change after it was made or signed' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_job_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF (NEW."Id", NEW."ClientId", NEW."EndpointId", NEW."BatchId", NEW."Type", NEW."Language",
              NEW."ScriptSha256", NEW."RunAs", NEW."RunAsUserId", NEW."CreatedAt", NEW."ValidUntil", NEW."InitiatedByUserId",
              NEW."InitiatedByName")
             IS DISTINCT FROM
             (OLD."Id", OLD."ClientId", OLD."EndpointId", OLD."BatchId", OLD."Type", OLD."Language",
              OLD."ScriptSha256", OLD."RunAs", OLD."RunAsUserId", OLD."CreatedAt", OLD."ValidUntil", OLD."InitiatedByUserId",
              OLD."InitiatedByName")
             OR (NEW."ScriptId" IS NOT NULL AND NEW."ScriptId" IS DISTINCT FROM OLD."ScriptId")
             OR (NEW."ScriptVersionId" IS NOT NULL AND NEW."ScriptVersionId" IS DISTINCT FROM OLD."ScriptVersionId")
             OR (NEW."TaskId" IS NOT NULL AND NEW."TaskId" IS DISTINCT FROM OLD."TaskId")
             OR (NEW."TaskRunId" IS NOT NULL AND NEW."TaskRunId" IS DISTINCT FROM OLD."TaskRunId")
             OR (NEW."TaskStepId" IS NOT NULL AND NEW."TaskStepId" IS DISTINCT FROM OLD."TaskStepId")
             OR (NEW."TaskRetryId" IS NOT NULL AND NEW."TaskRetryId" IS DISTINCT FROM OLD."TaskRetryId")
             OR (NEW."ExitStatus" IS DISTINCT FROM OLD."ExitStatus"
                 AND NOT (OLD."ExitStatus" IS NULL AND OLD."CompletedAt" IS NULL AND NEW."CompletedAt" IS NOT NULL)) THEN
            RAISE EXCEPTION 'job %: what was requested cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF NEW."State" = 'PendingSignature' AND OLD."State" <> 'PendingSignature' THEN
            RAISE EXCEPTION 'job %: a job never waits for a signature again', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF (OLD."Payload" IS NOT NULL AND NEW."Payload" IS DISTINCT FROM OLD."Payload")
             OR (OLD."Signature" IS NOT NULL AND NEW."Signature" IS DISTINCT FROM OLD."Signature") THEN
            RAISE EXCEPTION 'job %: a signed job cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF OLD."SignedAt" IS NOT NULL AND NEW."SignedAt" IS DISTINCT FROM OLD."SignedAt" THEN
            RAISE EXCEPTION 'job %: when it was signed cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          -- Emptying a reference is for the foreign keys alone, which run as the owner of the table.
          IF current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers')
             AND ((OLD."TaskId" IS NOT NULL AND NEW."TaskId" IS NULL) OR (OLD."TaskRunId" IS NOT NULL AND NEW."TaskRunId" IS NULL)
                  OR (OLD."TaskStepId" IS NOT NULL AND NEW."TaskStepId" IS NULL) OR (OLD."TaskRetryId" IS NOT NULL AND NEW."TaskRetryId" IS NULL)) THEN
            RAISE EXCEPTION 'job %: the task it belongs to cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          -- How a job ran is what its agent reported to the gateway, and nobody else's word.
          IF current_user IN ('fleeto_web', 'fleeto_signer', 'fleeto_workers')
             AND ((NEW."Result", NEW."ExitCode", NEW."ExitStatus", NEW."StartedAt") IS DISTINCT FROM (OLD."Result", OLD."ExitCode", OLD."ExitStatus", OLD."StartedAt")
                  OR (NEW."State" IS DISTINCT FROM OLD."State" AND NEW."State" IN ('Running', 'Succeeded', 'Failed'))) THEN
            RAISE EXCEPTION 'job %: only the gateway writes how it ran', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF current_user = 'fleeto_workers' AND NEW."State" IS DISTINCT FROM OLD."State"
             AND NOT (NEW."State" IN ('Refused', 'Expired', 'Lost') AND OLD."State" IN ('PendingSignature', 'Queued', 'Running')) THEN
            RAISE EXCEPTION 'job %: the workers only close a job that did not end', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_audit_gateway() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers') THEN
            -- From the sequence itself: nobody takes the number of an entry that is still to come.
            NEW."Id" := nextval(pg_get_serial_sequence('public."AuditEntries"', 'Id'));
          END IF;
          IF current_user = 'fleeto_workers' THEN
            IF NEW."ActorType" IS DISTINCT FROM 'System' OR (NEW."ActorId", NEW."ActorName") NOT IN
                 (('fleeto-workers', 'fleeto-workers'), ('security-monitor', 'Security monitor'), ('system', 'System')) THEN
              RAISE EXCEPTION 'The workers write audit entries only in their own name' USING ERRCODE = 'insufficient_privilege';
            END IF;
            NEW."Time" := now();
            RETURN NEW;
          ELSIF current_user = 'fleeto_signer' THEN
            IF NEW."ActorType" IS NULL OR NEW."ActorType" NOT IN ('System', 'Agent')
               OR (NEW."ActorType" = 'System' AND (NEW."ActorId", NEW."ActorName") IS DISTINCT FROM ('fleeto-signer', 'fleeto-signer')) THEN
              RAISE EXCEPTION 'The signer writes audit entries only in its own name or that of an agent' USING ERRCODE = 'insufficient_privilege';
            END IF;
            NEW."Time" := now();
            RETURN NEW;
          ELSIF current_user <> 'fleeto_gateway' THEN
            RETURN NEW;
          END IF;
          IF NEW."ActorType" = 'System' THEN
            IF NEW."ActorId" IS DISTINCT FROM 'fleeto-gateway' OR NEW."ActorName" IS DISTINCT FROM 'fleeto-gateway'
               OR NEW."Action" NOT IN ('remote_session.ended', 'agent.uninstall_accepted', 'endpoint.storage_limit', 'agent_release.installed') THEN
              RAISE EXCEPTION 'The gateway writes only the audit entries of what it does itself' USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF NEW."ActorType" IS DISTINCT FROM 'User' OR NEW."TargetType" IS DISTINCT FROM 'RemoteSession'
             OR NEW."Action" NOT IN ('remote_session.started', 'remote_session.joined', 'remote_session.left', 'remote_session.refused', 'remote_session.ended')
             OR NOT EXISTS (SELECT 1 FROM public."RemoteSessionParticipants" p WHERE p."SessionId" = NEW."TargetId"::uuid AND p."ClientId" = NEW."ClientId"
                              AND p."UserId"::text = NEW."ActorId" AND p."UserName" = NEW."ActorName") THEN
            RAISE EXCEPTION 'The gateway writes only the audit entries of what it does itself' USING ERRCODE = 'insufficient_privilege';
          END IF;
          NEW."Time" := now();
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_job_new_state() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers')
             AND (NEW."State" <> 'PendingSignature' OR NEW."SignedAt" IS NOT NULL OR NEW."Signature" IS NOT NULL OR NEW."Payload" IS NOT NULL
                  OR NEW."StartedAt" IS NOT NULL OR NEW."CompletedAt" IS NOT NULL OR NEW."Result" IS NOT NULL OR NEW."ExitCode" IS NOT NULL
                  OR NEW."ExitStatus" IS NOT NULL) THEN
            RAISE EXCEPTION 'A new job waits for its signature' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;
        DROP TRIGGER IF EXISTS "TR_Jobs_NewState" ON "Jobs";
        CREATE TRIGGER "TR_Jobs_NewState" BEFORE INSERT ON "Jobs" FOR EACH ROW EXECUTE FUNCTION fleeto_job_new_state();

        CREATE OR REPLACE FUNCTION fleeto_agent_certificate_revoked() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          -- Moving an endpoint to another client runs as the owner of the table and takes its revoked certificates along.
          IF OLD."RevokedAt" IS NOT NULL AND current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers') THEN
            RAISE EXCEPTION 'certificate %: a revocation is final', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;
        DROP TRIGGER IF EXISTS "TR_AgentCertificates_Revoked" ON "AgentCertificates";
        CREATE TRIGGER "TR_AgentCertificates_Revoked" BEFORE UPDATE ON "AgentCertificates" FOR EACH ROW EXECUTE FUNCTION fleeto_agent_certificate_revoked();

        CREATE OR REPLACE FUNCTION fleeto_patch_deployment_request() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF current_user <> 'fleeto_workers' THEN
            RETURN NEW;
          END IF;
          IF TG_OP = 'INSERT' THEN
            IF NEW."Engine" = 'Fleeto' AND NEW."RequestedByUserId" <> '00000000-0000-0000-0000-000000000000' THEN
              RAISE EXCEPTION 'The workers do not start a deployment for a user' USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF (OLD."Engine" = 'Fleeto' OR NEW."Engine" = 'Fleeto')
             AND (NEW."Id", NEW."ClientId", NEW."BatchId", NEW."Engine", NEW."Scope", NEW."AutoReboot", NEW."SecurityOnly", NEW."AllowRestartPostpone",
                  NEW."WarnServerUsers", NEW."RequestedByUserId", NEW."RequestedByName", NEW."RequestedAt", NEW."PatchPolicyId", NEW."RoundAt", NEW."FeatureUpdate")
                 IS DISTINCT FROM
                 (OLD."Id", OLD."ClientId", OLD."BatchId", OLD."Engine", OLD."Scope", OLD."AutoReboot", OLD."SecurityOnly", OLD."AllowRestartPostpone",
                  OLD."WarnServerUsers", OLD."RequestedByUserId", OLD."RequestedByName", OLD."RequestedAt", OLD."PatchPolicyId", OLD."RoundAt", OLD."FeatureUpdate") THEN
            RAISE EXCEPTION 'deployment %: what was asked for cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;
        DROP TRIGGER IF EXISTS "TR_PatchDeployments_Request" ON "PatchDeployments";
        CREATE TRIGGER "TR_PatchDeployments_Request" BEFORE INSERT OR UPDATE ON "PatchDeployments" FOR EACH ROW EXECUTE FUNCTION fleeto_patch_deployment_request();

        CREATE OR REPLACE FUNCTION fleeto_patch_deployment_updates() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          -- Retention deletes the deployment; its updates follow through the foreign key, which runs as the owner of the table.
          IF current_user = 'fleeto_workers' AND EXISTS (
               SELECT 1 FROM "PatchDeployments" d WHERE d."Engine" = 'Fleeto'
                 AND ((TG_OP <> 'INSERT' AND d."Id" = OLD."DeploymentId") OR (TG_OP <> 'DELETE' AND d."Id" = NEW."DeploymentId"))) THEN
            RAISE EXCEPTION 'The updates a user chose cannot be changed' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
        END $$;
        DROP TRIGGER IF EXISTS "TR_PatchDeploymentUpdates_Request" ON "PatchDeploymentUpdates";
        CREATE TRIGGER "TR_PatchDeploymentUpdates_Request" BEFORE INSERT OR UPDATE OR DELETE ON "PatchDeploymentUpdates"
          FOR EACH ROW EXECUTE FUNCTION fleeto_patch_deployment_updates();

        CREATE OR REPLACE FUNCTION fleeto_agent_installer_link() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          -- Only the workers read the link from Action1. Web may clear it; what an earlier release pastes is left out, not refused.
          IF current_user = 'fleeto_web' THEN
            IF TG_OP = 'INSERT' OR NEW."ExternalTenantId" IS DISTINCT FROM OLD."ExternalTenantId" THEN
              NEW."AgentInstallerUrl" := '';
              NEW."AgentInstallerReadAt" := NULL;
            ELSE
              IF NEW."AgentInstallerUrl" <> '' THEN
                NEW."AgentInstallerUrl" := OLD."AgentInstallerUrl";
              END IF;
              IF NEW."AgentInstallerReadAt" IS NOT NULL THEN
                NEW."AgentInstallerReadAt" := OLD."AgentInstallerReadAt";
              END IF;
            END IF;
          END IF;
          RETURN NEW;
        END $$;
        DROP TRIGGER IF EXISTS "TR_IntegrationMappings_InstallerLink" ON "IntegrationMappings";
        CREATE TRIGGER "TR_IntegrationMappings_InstallerLink" BEFORE INSERT OR UPDATE ON "IntegrationMappings"
          FOR EACH ROW EXECUTE FUNCTION fleeto_agent_installer_link();

        -- What was signed before this release counts too, as far as its jobs are still there.
        INSERT INTO "SignedTaskSteps" ("JobId", "ClientId", "EndpointId", "TaskId", "RunId", "StepId", "RetryId", "SignedAt")
        SELECT j."Id", j."ClientId", j."EndpointId", j."TaskId", j."TaskRunId", j."TaskStepId", j."TaskRetryId", j."SignedAt" FROM "Jobs" j
        WHERE j."SignedAt" > now() - interval '100 days' AND j."TaskId" IS NOT NULL AND j."TaskRunId" IS NOT NULL;
        INSERT INTO "SignedPatchRounds" ("JobId", "ClientId", "EndpointId", "PatchPolicyId", "RoundAt", "FeatureUpdate", "Attempt", "SignedAt")
        SELECT j."Id", j."ClientId", j."EndpointId", d."PatchPolicyId", d."RoundAt", d."FeatureUpdate", j."PatchAttempt", j."SignedAt"
        FROM "Jobs" j JOIN "PatchDeployments" d ON d."Id" = j."PatchDeploymentId"
        WHERE j."SignedAt" > now() - interval '100 days' AND d."RoundAt" IS NOT NULL AND d."PatchPolicyId" IS NOT NULL
        ON CONFLICT DO NOTHING;
        -- A pasted link nobody could check against the organization is read from Action1 again.
        UPDATE "IntegrationMappings" SET "AgentInstallerUrl" = '', "AgentInstallerReadAt" = NULL WHERE "AgentInstallerUrl" <> '';
        """;

    /// <summary>
    /// Two decisions of an admin only web writes (0.9.1): which link of the Action1 agent was confirmed, and that an integration is to be
    /// removed. The workers read links from outside, so they never confirm one, and they delete an integration only after such a request.
    /// Can run again.
    /// </summary>
    public const string AdminDecisionsUp = """
        CREATE OR REPLACE FUNCTION fleeto_agent_installer_confirmation() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF current_user IN ('fleeto_workers', 'fleeto_gateway', 'fleeto_signer') AND (
               (TG_OP = 'INSERT' AND (NEW."AgentInstallerConfirmedSha256" IS NOT NULL OR NEW."AgentInstallerConfirmedAt" IS NOT NULL
                                      OR NEW."AgentInstallerConfirmedByName" IS NOT NULL))
               OR (TG_OP = 'UPDATE' AND (NEW."AgentInstallerConfirmedSha256", NEW."AgentInstallerConfirmedAt", NEW."AgentInstallerConfirmedByName")
                   IS DISTINCT FROM (OLD."AgentInstallerConfirmedSha256", OLD."AgentInstallerConfirmedAt", OLD."AgentInstallerConfirmedByName"))) THEN
            RAISE EXCEPTION 'Only web records that an admin confirmed an installer link' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;
        DROP TRIGGER IF EXISTS "TR_IntegrationMappings_InstallerConfirmation" ON "IntegrationMappings";
        CREATE TRIGGER "TR_IntegrationMappings_InstallerConfirmation" BEFORE INSERT OR UPDATE ON "IntegrationMappings"
          FOR EACH ROW EXECUTE FUNCTION fleeto_agent_installer_confirmation();

        CREATE OR REPLACE FUNCTION fleeto_integration_removal() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF current_user = 'fleeto_workers' THEN
            IF TG_OP = 'DELETE' THEN
              IF OLD."RemovalRequestedAt" IS NULL THEN
                RAISE EXCEPTION 'The workers remove an integration only after an admin asked for it' USING ERRCODE = 'insufficient_privilege';
              END IF;
              RETURN OLD;
            ELSIF (NEW."RemovalRequestedAt", NEW."RemovalRequestedByName") IS DISTINCT FROM (OLD."RemovalRequestedAt", OLD."RemovalRequestedByName") THEN
              RAISE EXCEPTION 'Only web asks for the removal of an integration' USING ERRCODE = 'insufficient_privilege';
            END IF;
          END IF;
          RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
        END $$;
        DROP TRIGGER IF EXISTS "TR_Integrations_Removal" ON "Integrations";
        CREATE TRIGGER "TR_Integrations_Removal" BEFORE UPDATE OR DELETE ON "Integrations"
          FOR EACH ROW EXECUTE FUNCTION fleeto_integration_removal();
        """;

    public const string AdminDecisionsDown = """
        DROP TRIGGER IF EXISTS "TR_IntegrationMappings_InstallerConfirmation" ON "IntegrationMappings";
        DROP FUNCTION IF EXISTS fleeto_agent_installer_confirmation();
        DROP TRIGGER IF EXISTS "TR_Integrations_Removal" ON "Integrations";
        DROP FUNCTION IF EXISTS fleeto_integration_removal();
        """;

    /// <summary>The functions as they were before.</summary>
    public const string Down = """
        DROP TRIGGER IF EXISTS "TR_Jobs_NewState" ON "Jobs";
        DROP FUNCTION IF EXISTS fleeto_job_new_state();
        DROP TRIGGER IF EXISTS "TR_AgentCertificates_Revoked" ON "AgentCertificates";
        DROP FUNCTION IF EXISTS fleeto_agent_certificate_revoked();
        DROP TRIGGER IF EXISTS "TR_PatchDeployments_Request" ON "PatchDeployments";
        DROP FUNCTION IF EXISTS fleeto_patch_deployment_request();
        DROP TRIGGER IF EXISTS "TR_PatchDeploymentUpdates_Request" ON "PatchDeploymentUpdates";
        DROP FUNCTION IF EXISTS fleeto_patch_deployment_updates();
        DROP TRIGGER IF EXISTS "TR_IntegrationMappings_InstallerLink" ON "IntegrationMappings";
        DROP FUNCTION IF EXISTS fleeto_agent_installer_link();

        CREATE OR REPLACE FUNCTION fleeto_endpoint_gateway_columns() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
          gateway_columns CONSTANT text[] := ARRAY[
            'AgentVersion', 'AppliedConfigVersion', 'Architecture', 'DetectedClass', 'Hostname', 'IsOnline', 'LastSeenAt',
            'OsName', 'OsPlatform', 'OsVersion', 'PublicIpAddress', 'PublicIpSeenAt', 'ReportedClass', 'SignedInUsersAt',
            'SignedInUsersJson', 'UpdatedAt', 'WatchdogLastSeenAt', 'WatchdogOnline', 'WatchdogVersion'];
        BEGIN
          IF current_user = 'fleeto_gateway' THEN
            IF NEW."DetectedClass" IS DISTINCT FROM OLD."DetectedClass" THEN
              NEW."ReportedClass" := NEW."DetectedClass";
              NEW."DetectedClass" := OLD."DetectedClass";
            END IF;
            IF (to_jsonb(NEW) - gateway_columns) IS DISTINCT FROM (to_jsonb(OLD) - gateway_columns) THEN
              RAISE EXCEPTION 'endpoint %: the gateway can change only its online state and what the agent reports', OLD."Id"
                USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF current_user = 'fleeto_workers' THEN
            IF (NEW."Tier", NEW."ManagedSince") IS DISTINCT FROM (OLD."Tier", OLD."ManagedSince") THEN
              RAISE EXCEPTION 'endpoint %: the workers cannot change its tier', OLD."Id"
                USING ERRCODE = 'insufficient_privilege';
            END IF;
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_signing_request_origin() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF NEW."Kind" IN ('AgentEnrollment', 'AgentRenewal', 'GatewayCertificate', 'AgentRecovery', 'WatchdogCertificate') THEN
            IF current_user IN ('fleeto_web', 'fleeto_workers', 'fleeto_signer') THEN
              RAISE EXCEPTION '% requests may only be created by the gateway', NEW."Kind" USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF NEW."Kind" = 'AgentConfig' THEN
            IF current_user IN ('fleeto_web', 'fleeto_gateway') THEN
              RAISE EXCEPTION 'AgentConfig requests may only be created by the workers or the signer' USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF NEW."Kind" = 'Job' THEN
            IF current_user IN ('fleeto_gateway', 'fleeto_signer') THEN
              RAISE EXCEPTION 'Job requests may only be created by web or the workers' USING ERRCODE = 'insufficient_privilege';
            ELSIF current_user = 'fleeto_workers' THEN
              -- Nested, not AND: only the workers' request may look at the job.
              IF NOT EXISTS (
                  SELECT 1 FROM "Jobs" j WHERE j."Id" = NEW."SubjectId" AND j."ClientId" = NEW."ClientId"
                    AND (j."Type" = 'Action1Agent' OR (j."Type" IN ('Script', 'Restart') AND j."TaskId" IS NOT NULL)
                         OR (j."Type" = 'Restart' AND EXISTS (SELECT 1 FROM "EndpointRestarts" e WHERE e."JobId" = j."Id" AND e."State" = 'Started'))
                         OR (j."Type" = 'PatchInstall' AND j."PatchDeploymentId" IS NOT NULL))
                    AND j."InitiatedByUserId" = '00000000-0000-0000-0000-000000000000' AND j."State" = 'PendingSignature') THEN
                RAISE EXCEPTION 'The workers may only request the signature of an automatic installation of the Action1 agent, of a round, of a planned restart or of a job of a task'
                  USING ERRCODE = 'insufficient_privilege';
              END IF;
            END IF;
          ELSIF NEW."Kind" IN ('RemoteSessionToken', 'AgentUninstall') THEN
            IF current_user IN ('fleeto_gateway', 'fleeto_workers', 'fleeto_signer') THEN
              RAISE EXCEPTION '% requests may only be created by web', NEW."Kind" USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF current_user IN ('fleeto_web', 'fleeto_workers', 'fleeto_signer', 'fleeto_gateway') THEN
            RAISE EXCEPTION 'Unknown signing request kind %', NEW."Kind" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_task_step_retry_origin() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF TG_OP = 'INSERT' THEN
            IF current_user IN ('fleeto_workers', 'fleeto_gateway', 'fleeto_signer') THEN
              RAISE EXCEPTION 'Only web asks to run a step again' USING ERRCODE = 'insufficient_privilege';
            ELSIF NEW."RequestedByUserId" = '00000000-0000-0000-0000-000000000000' OR NEW."JobId" IS NOT NULL OR NEW."HandledAt" IS NOT NULL
                OR NEW."FinishedAt" IS NOT NULL OR NEW."Reason" IS NOT NULL THEN
              RAISE EXCEPTION 'A step run again names a user and starts without a job' USING ERRCODE = 'insufficient_privilege';
            ELSIF NOT EXISTS (SELECT 1 FROM "AutomationTaskRunTargets" t WHERE t."RunId" = NEW."RunId" AND t."EndpointId" = NEW."EndpointId"
                                AND t."ClientId" = NEW."ClientId" AND t."AutomationTaskId" = NEW."AutomationTaskId")
                OR NOT EXISTS (SELECT 1 FROM "AutomationTaskSteps" s WHERE s."Id" = NEW."TaskStepId" AND s."AutomationTaskId" = NEW."AutomationTaskId") THEN
              RAISE EXCEPTION 'A step run again belongs to the task of its run' USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF (NEW."Id", NEW."RunId", NEW."EndpointId", NEW."ClientId", NEW."AutomationTaskId", NEW."TaskStepId", NEW."RequestedByUserId",
                 NEW."RequestedByName", NEW."RequestedAt")
                IS DISTINCT FROM
                (OLD."Id", OLD."RunId", OLD."EndpointId", OLD."ClientId", OLD."AutomationTaskId", OLD."TaskStepId", OLD."RequestedByUserId",
                 OLD."RequestedByName", OLD."RequestedAt")
              OR (OLD."JobId" IS NOT NULL AND NEW."JobId" IS NOT NULL AND NEW."JobId" <> OLD."JobId")
              OR (OLD."FinishedAt" IS NOT NULL AND NEW."FinishedAt" IS NULL) THEN
            RAISE EXCEPTION 'What was asked of a step run again cannot be changed' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_endpoint_restart_origin() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF TG_OP = 'INSERT' THEN
            IF current_user IN ('fleeto_workers', 'fleeto_gateway', 'fleeto_signer') THEN
              RAISE EXCEPTION 'Only web plans a restart' USING ERRCODE = 'insufficient_privilege';
            ELSIF current_user = 'fleeto_web' AND (NEW."RequestedByUserId" = '00000000-0000-0000-0000-000000000000' OR NEW."State" <> 'Planned'
                OR NEW."JobId" IS NOT NULL OR NEW."ClosedAt" IS NOT NULL) THEN
              RAISE EXCEPTION 'A planned restart names a user and starts without a job' USING ERRCODE = 'insufficient_privilege';
            END IF;
            RETURN NEW;
          END IF;
          IF (NEW."Id", NEW."ClientId", NEW."EndpointId", NEW."DueAt", NEW."RequestedByUserId", NEW."RequestedByName", NEW."RequestedAt")
             IS DISTINCT FROM
             (OLD."Id", OLD."ClientId", OLD."EndpointId", OLD."DueAt", OLD."RequestedByUserId", OLD."RequestedByName", OLD."RequestedAt")
             OR (OLD."ClosedAt" IS NOT NULL AND (NEW."ClosedAt", NEW."State") IS DISTINCT FROM (OLD."ClosedAt", OLD."State"))
             OR (OLD."JobId" IS NOT NULL AND NEW."JobId" IS NOT NULL AND NEW."JobId" <> OLD."JobId") THEN
            RAISE EXCEPTION 'What was planned of a restart cannot be changed' USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF current_user = 'fleeto_web' AND (NEW."State" <> 'Cancelled' OR OLD."State" NOT IN ('Planned', 'Failed')
              OR NEW."JobId" IS DISTINCT FROM OLD."JobId") THEN
            RAISE EXCEPTION 'Web only cancels a planned restart or dismisses a failed one' USING ERRCODE = 'insufficient_privilege';
          ELSIF current_user = 'fleeto_workers' AND NEW."State" IS DISTINCT FROM OLD."State" AND NOT (
              (OLD."State" = 'Planned' AND NEW."State" IN ('Started', 'Failed'))
              OR (OLD."State" = 'Started' AND NEW."State" IN ('Completed', 'Failed', 'Cancelled'))) THEN
            RAISE EXCEPTION 'The workers only start a planned restart and record how it ended' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_agent_uninstall_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF NEW."ClientId" IS DISTINCT FROM OLD."ClientId" OR NEW."EndpointId" IS DISTINCT FROM OLD."EndpointId"
             OR NEW."Fingerprints" IS DISTINCT FROM OLD."Fingerprints" OR NEW."RequestedByUserId" IS DISTINCT FROM OLD."RequestedByUserId"
             OR NEW."RequestedAt" IS DISTINCT FROM OLD."RequestedAt" OR NEW."ExpiresAt" IS DISTINCT FROM OLD."ExpiresAt"
             OR (OLD."SignedAt" IS NOT NULL AND (NEW."Payload" IS DISTINCT FROM OLD."Payload" OR NEW."Signature" IS DISTINCT FROM OLD."Signature"
                 OR NEW."SigningKeyId" IS DISTINCT FROM OLD."SigningKeyId" OR NEW."SignedAt" IS DISTINCT FROM OLD."SignedAt"))
             OR (current_user = 'fleeto_gateway' AND (NEW."Payload" IS DISTINCT FROM OLD."Payload" OR NEW."Signature" IS DISTINCT FROM OLD."Signature"
                 OR NEW."SignedAt" IS DISTINCT FROM OLD."SignedAt" OR NEW."RefusalReason" IS DISTINCT FROM OLD."RefusalReason")) THEN
            RAISE EXCEPTION 'An uninstall request cannot change after it was made or signed' USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_job_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF (NEW."Id", NEW."ClientId", NEW."EndpointId", NEW."BatchId", NEW."Type", NEW."Language",
              NEW."ScriptSha256", NEW."RunAs", NEW."RunAsUserId", NEW."CreatedAt", NEW."ValidUntil", NEW."InitiatedByUserId",
              NEW."InitiatedByName")
             IS DISTINCT FROM
             (OLD."Id", OLD."ClientId", OLD."EndpointId", OLD."BatchId", OLD."Type", OLD."Language",
              OLD."ScriptSha256", OLD."RunAs", OLD."RunAsUserId", OLD."CreatedAt", OLD."ValidUntil", OLD."InitiatedByUserId",
              OLD."InitiatedByName")
             OR (NEW."ScriptId" IS NOT NULL AND NEW."ScriptId" IS DISTINCT FROM OLD."ScriptId")
             OR (NEW."ScriptVersionId" IS NOT NULL AND NEW."ScriptVersionId" IS DISTINCT FROM OLD."ScriptVersionId")
             OR (NEW."TaskId" IS NOT NULL AND NEW."TaskId" IS DISTINCT FROM OLD."TaskId")
             OR (NEW."TaskRunId" IS NOT NULL AND NEW."TaskRunId" IS DISTINCT FROM OLD."TaskRunId")
             OR (NEW."TaskStepId" IS NOT NULL AND NEW."TaskStepId" IS DISTINCT FROM OLD."TaskStepId")
             OR (NEW."TaskRetryId" IS NOT NULL AND NEW."TaskRetryId" IS DISTINCT FROM OLD."TaskRetryId")
             OR (NEW."ExitStatus" IS DISTINCT FROM OLD."ExitStatus"
                 AND NOT (OLD."ExitStatus" IS NULL AND OLD."CompletedAt" IS NULL AND NEW."CompletedAt" IS NOT NULL)) THEN
            RAISE EXCEPTION 'job %: what was requested cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF NEW."State" = 'PendingSignature' AND OLD."State" <> 'PendingSignature' THEN
            RAISE EXCEPTION 'job %: a job never waits for a signature again', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF (OLD."Payload" IS NOT NULL AND NEW."Payload" IS DISTINCT FROM OLD."Payload")
             OR (OLD."Signature" IS NOT NULL AND NEW."Signature" IS DISTINCT FROM OLD."Signature") THEN
            RAISE EXCEPTION 'job %: a signed job cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_audit_gateway() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF current_user <> 'fleeto_gateway' THEN
            RETURN NEW;
          END IF;
          IF NEW."ActorType" = 'System' THEN
            IF NEW."ActorId" IS DISTINCT FROM 'fleeto-gateway' OR NEW."ActorName" IS DISTINCT FROM 'fleeto-gateway'
               OR NEW."Action" NOT IN ('remote_session.ended', 'agent.uninstall_accepted', 'endpoint.storage_limit', 'agent_release.installed') THEN
              RAISE EXCEPTION 'The gateway writes only the audit entries of what it does itself' USING ERRCODE = 'insufficient_privilege';
            END IF;
          ELSIF NEW."ActorType" IS DISTINCT FROM 'User' OR NEW."TargetType" IS DISTINCT FROM 'RemoteSession'
             OR NEW."Action" NOT IN ('remote_session.started', 'remote_session.joined', 'remote_session.left', 'remote_session.refused', 'remote_session.ended')
             OR NOT EXISTS (SELECT 1 FROM "RemoteSessionParticipants" p WHERE p."SessionId" = NEW."TargetId"::uuid AND p."ClientId" = NEW."ClientId"
                              AND p."UserId"::text = NEW."ActorId" AND p."UserName" = NEW."ActorName") THEN
            RAISE EXCEPTION 'The gateway writes only the audit entries of what it does itself' USING ERRCODE = 'insufficient_privilege';
          END IF;
          NEW."Time" := now();
          RETURN NEW;
        END $$;
        """;
}
