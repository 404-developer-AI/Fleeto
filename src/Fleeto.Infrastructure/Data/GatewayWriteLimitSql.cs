namespace Fleeto.Infrastructure.Data;

/// <summary>
/// What the gateway may write besides its own state (security review of 0.9.0, migration GatewayWriteLimits). The gateway writes only the
/// audit actions it performs, in its own name or in the name of a technician who takes part in that remote session, and the database
/// sets the time: before this a compromised gateway could write any audit entry, which nobody can remove from the append-only log.
/// GatewayWriteLimitTests keeps the actions here equal to the ones in the source of the gateway. The name of the technician joins what
/// was requested and never changes: the signer puts it in a job and in a remote session token, and the person at the endpoint reads it
/// in the consent prompt and the banner. Expand/contract: the previous release writes nothing these rules refuse.
/// </summary>
public static class GatewayWriteLimitSql
{
    public const string Up = """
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
        CREATE TRIGGER "TR_AuditEntries_Gateway" BEFORE INSERT ON "AuditEntries" FOR EACH ROW EXECUTE FUNCTION fleeto_audit_gateway();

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

        CREATE OR REPLACE FUNCTION fleeto_remote_session_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF (NEW."Id", NEW."ClientId", NEW."EndpointId", NEW."Kind", NEW."Component", NEW."WindowsSessionId", NEW."StartedByUserId",
              NEW."CreatedAt", NEW."StartedByName")
             IS DISTINCT FROM
             (OLD."Id", OLD."ClientId", OLD."EndpointId", OLD."Kind", OLD."Component", OLD."WindowsSessionId", OLD."StartedByUserId",
              OLD."CreatedAt", OLD."StartedByName") THEN
            RAISE EXCEPTION 'remote session %: what was requested cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_remote_participant_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF (NEW."Id", NEW."SessionId", NEW."ClientId", NEW."EndpointId", NEW."UserId", NEW."BrowserPublicKey", NEW."CreatedAt",
              NEW."UserName")
             IS DISTINCT FROM
             (OLD."Id", OLD."SessionId", OLD."ClientId", OLD."EndpointId", OLD."UserId", OLD."BrowserPublicKey", OLD."CreatedAt",
              OLD."UserName") THEN
            RAISE EXCEPTION 'remote session participant %: what was requested cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF NEW."State" = 'Requested' AND OLD."State" <> 'Requested' THEN
            RAISE EXCEPTION 'remote session participant %: a participant never waits for a signature again', OLD."Id"
              USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF (OLD."TokenPayload" IS NOT NULL AND NEW."TokenPayload" IS DISTINCT FROM OLD."TokenPayload")
             OR (OLD."TokenSignature" IS NOT NULL AND NEW."TokenSignature" IS DISTINCT FROM OLD."TokenSignature") THEN
            RAISE EXCEPTION 'remote session participant %: a signed token cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;
        """;

    /// <summary>The functions as ImmutableSigningBindings made them; the one of jobs is TaskStepRetries.JobBindingSql.</summary>
    public const string Down = """
        DROP TRIGGER IF EXISTS "TR_AuditEntries_Gateway" ON "AuditEntries";
        DROP FUNCTION IF EXISTS fleeto_audit_gateway();

        CREATE OR REPLACE FUNCTION fleeto_remote_session_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF (NEW."Id", NEW."ClientId", NEW."EndpointId", NEW."Kind", NEW."Component", NEW."WindowsSessionId", NEW."StartedByUserId",
              NEW."CreatedAt")
             IS DISTINCT FROM
             (OLD."Id", OLD."ClientId", OLD."EndpointId", OLD."Kind", OLD."Component", OLD."WindowsSessionId", OLD."StartedByUserId",
              OLD."CreatedAt") THEN
            RAISE EXCEPTION 'remote session %: what was requested cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;

        CREATE OR REPLACE FUNCTION fleeto_remote_participant_binding() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF (NEW."Id", NEW."SessionId", NEW."ClientId", NEW."EndpointId", NEW."UserId", NEW."BrowserPublicKey", NEW."CreatedAt")
             IS DISTINCT FROM
             (OLD."Id", OLD."SessionId", OLD."ClientId", OLD."EndpointId", OLD."UserId", OLD."BrowserPublicKey", OLD."CreatedAt") THEN
            RAISE EXCEPTION 'remote session participant %: what was requested cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF NEW."State" = 'Requested' AND OLD."State" <> 'Requested' THEN
            RAISE EXCEPTION 'remote session participant %: a participant never waits for a signature again', OLD."Id"
              USING ERRCODE = 'insufficient_privilege';
          END IF;
          IF (OLD."TokenPayload" IS NOT NULL AND NEW."TokenPayload" IS DISTINCT FROM OLD."TokenPayload")
             OR (OLD."TokenSignature" IS NOT NULL AND NEW."TokenSignature" IS DISTINCT FROM OLD."TokenSignature") THEN
            RAISE EXCEPTION 'remote session participant %: a signed token cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
          END IF;
          RETURN NEW;
        END $$;
        """;
}
