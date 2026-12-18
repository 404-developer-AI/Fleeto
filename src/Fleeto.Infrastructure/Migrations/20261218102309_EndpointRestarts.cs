using System;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class EndpointRestarts : Migration
    {
        /// <summary>
        /// The rule of jobs as of 0.9.0 (Restart now and Restart later): web writes a restart for a user, never one of a task; the workers
        /// write one without a task only while a restart a user planned on that endpoint is due. Otherwise as
        /// <see cref="TaskStepRetries.JobOriginSql"/>.
        /// </summary>
        internal const string JobOriginSql = """
            CREATE OR REPLACE FUNCTION fleeto_job_origin() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF current_user = 'fleeto_workers' THEN
                IF NEW."InitiatedByUserId" <> '00000000-0000-0000-0000-000000000000' THEN
                  RAISE EXCEPTION 'The workers may only write a job without a user' USING ERRCODE = 'insufficient_privilege';
                ELSIF NEW."TaskRetryId" IS NOT NULL AND (NEW."TaskStepId" IS NULL OR NEW."Type" NOT IN ('Script', 'Restart') OR NOT EXISTS (
                    SELECT 1 FROM "AutomationTaskStepRetries" x WHERE x."Id" = NEW."TaskRetryId" AND x."RunId" = NEW."TaskRunId"
                      AND x."EndpointId" = NEW."EndpointId" AND x."ClientId" = NEW."ClientId" AND x."AutomationTaskId" = NEW."TaskId"
                      AND x."TaskStepId" = NEW."TaskStepId" AND x."JobId" IS NULL AND x."FinishedAt" IS NULL)) THEN
                  RAISE EXCEPTION 'The workers may only run a step again for a retry a user asked for' USING ERRCODE = 'insufficient_privilege';
                ELSIF NEW."Type" IN ('Action1Agent', 'PatchInstall') THEN
                  NULL;
                ELSIF NEW."Type" = 'Restart' AND NEW."TaskId" IS NULL AND NEW."TaskRunId" IS NULL AND NEW."TaskStepId" IS NULL
                    AND EXISTS (SELECT 1 FROM "EndpointRestarts" e WHERE e."EndpointId" = NEW."EndpointId" AND e."ClientId" = NEW."ClientId"
                                  AND e."State" = 'Planned' AND e."DueAt" <= now() AND e."JobId" IS NULL) THEN
                  NULL;
                ELSIF NEW."TaskId" IS NOT NULL AND NEW."TaskRunId" IS NOT NULL AND NEW."RunAsUserId" IS NULL
                    AND EXISTS (SELECT 1 FROM "AutomationTaskRuns" r WHERE r."Id" = NEW."TaskRunId" AND r."AutomationTaskId" = NEW."TaskId"
                                  AND r."ClientId" = NEW."ClientId" AND (r."Trigger" <> 'Manual' OR r."InitiatedByUserId" IS NOT NULL))
                    AND (
                      (NEW."TaskStepId" IS NULL AND NEW."Type" = 'Script'
                        AND EXISTS (SELECT 1 FROM "AutomationTasks" t WHERE t."Id" = NEW."TaskId" AND t."Enabled"
                                      AND t."ScriptId" = NEW."ScriptId" AND t."RunAs" = NEW."RunAs"
                                      AND (t."ClientId" IS NULL OR t."ClientId" = NEW."ClientId")))
                      OR (NEW."TaskStepId" IS NOT NULL
                        AND EXISTS (SELECT 1 FROM "AutomationTaskSteps" s JOIN "AutomationTasks" t ON t."Id" = s."AutomationTaskId"
                                      WHERE s."Id" = NEW."TaskStepId" AND t."Id" = NEW."TaskId" AND t."Enabled"
                                        AND (t."ClientId" IS NULL OR t."ClientId" = NEW."ClientId")
                                        AND ((s."Kind" = 'Script' AND NEW."Type" = 'Script' AND s."ScriptId" = NEW."ScriptId" AND s."RunAs" = NEW."RunAs")
                                          OR (s."Kind" = 'Restart' AND NEW."Type" = 'Restart' AND NEW."ScriptId" IS NULL))))) THEN
                  NULL;
                ELSE
                  RAISE EXCEPTION 'The workers may only write an automatic installation of the Action1 agent, a round of a patch policy, a planned restart that is due or the job of a step of an enabled task'
                    USING ERRCODE = 'insufficient_privilege';
                END IF;
              ELSIF current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer')
                  AND (NEW."InitiatedByUserId" = '00000000-0000-0000-0000-000000000000' OR NEW."TaskRetryId" IS NOT NULL
                       OR (NEW."Type" = 'Restart' AND (current_user <> 'fleeto_web' OR NEW."TaskId" IS NOT NULL OR NEW."TaskRunId" IS NOT NULL))) THEN
                RAISE EXCEPTION 'A job without a user, a restart of a task or a step run again may only be written by the workers' USING ERRCODE = 'insufficient_privilege';
              END IF;
              RETURN NEW;
            END $$;
            """;

        /// <summary>As <see cref="PatchRounds.OriginFunctionSql"/>, and the workers may ask to sign the job of a planned restart.</summary>
        internal const string SigningRequestOriginSql = """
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
            """;

        /// <summary>
        /// Who changes a planned restart: only web plans one, for a user; what was asked never changes; web only cancels or dismisses, the
        /// workers only start one and record how it ended; a closed one stays closed. The foreign key that empties the job runs as the owner
        /// of the table.
        /// </summary>
        internal const string RestartOriginSql = """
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
            CREATE TRIGGER "TR_EndpointRestarts_Origin" BEFORE INSERT OR UPDATE ON "EndpointRestarts"
              FOR EACH ROW EXECUTE FUNCTION fleeto_endpoint_restart_origin();
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EndpointRestarts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    EndpointId = table.Column<Guid>(type: "uuid", nullable: false),
                    DueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EndpointRestarts", x => x.Id);
                    table.CheckConstraint("CK_EndpointRestarts_Closed", "(\"ClosedAt\" IS NOT NULL) = (\"State\" IN ('Completed', 'Cancelled'))");
                    table.ForeignKey(
                        name: "FK_EndpointRestarts_Endpoints_EndpointId_ClientId",
                        columns: x => new { x.EndpointId, x.ClientId },
                        principalTable: "Endpoints",
                        principalColumns: new[] { "Id", "ClientId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_EndpointRestarts_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EndpointRestarts_ClosedAt",
                table: "EndpointRestarts",
                column: "ClosedAt");

            migrationBuilder.CreateIndex(
                name: "IX_EndpointRestarts_EndpointId_ClientId",
                table: "EndpointRestarts",
                columns: new[] { "EndpointId", "ClientId" });

            migrationBuilder.CreateIndex(
                name: "IX_EndpointRestarts_JobId",
                table: "EndpointRestarts",
                column: "JobId");

            migrationBuilder.CreateIndex(
                name: "IX_EndpointRestarts_Open",
                table: "EndpointRestarts",
                column: "EndpointId",
                unique: true,
                filter: "\"ClosedAt\" IS NULL");

            migrationBuilder.Sql(RestartOriginSql);
            migrationBuilder.Sql(JobOriginSql);
            migrationBuilder.Sql(SigningRequestOriginSql);
            // A planned restart is deleted when its endpoint moves to another client: the function learns the table.
            migrationBuilder.Sql(EndpointMoveSql.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(TaskStepRetries.JobOriginSql);
            migrationBuilder.Sql(PatchRounds.OriginFunctionSql);
            migrationBuilder.DropTable(
                name: "EndpointRestarts");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS fleeto_endpoint_restart_origin();");
        }
    }
}
