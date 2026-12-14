using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PatchSecondAttempt : Migration
    {
        /// <summary>
        /// The second attempt of a round that a shutdown interrupted (PATCHING.md section 20): only the workers write one, only for a round
        /// whose first job the agent reported as interrupted by a restart of the endpoint. The attempt is frozen, and only the gateway writes
        /// what interrupted a job, so full control of the workers cannot give a round another attempt.
        /// </summary>
        private const string SecondAttemptSql = """
            CREATE OR REPLACE FUNCTION fleeto_job_patch_attempt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW."Interruption" IS NOT NULL AND current_user IN ('fleeto_web', 'fleeto_workers', 'fleeto_signer') THEN
                RAISE EXCEPTION 'A new job cannot be interrupted' USING ERRCODE = 'insufficient_privilege';
              END IF;
              IF NEW."PatchAttempt" <> 1 AND (current_user = 'fleeto_web' OR NOT EXISTS (
                   SELECT 1 FROM "Jobs" j JOIN "PatchDeployments" d ON d."Id" = j."PatchDeploymentId"
                   WHERE j."PatchDeploymentTargetId" = NEW."PatchDeploymentTargetId" AND j."PatchAttempt" = 1 AND j."EndpointId" = NEW."EndpointId"
                     AND j."State" = 'Lost' AND j."Interruption" = 'EndpointRestarted'
                     AND d."RoundAt" IS NOT NULL AND NOT d."FeatureUpdate")) THEN
                RAISE EXCEPTION 'A second attempt needs a round that a restart of the endpoint interrupted' USING ERRCODE = 'insufficient_privilege';
              END IF;
              RETURN NEW;
            END $$;
            DROP TRIGGER IF EXISTS "TR_Jobs_PatchAttempt" ON "Jobs";
            CREATE TRIGGER "TR_Jobs_PatchAttempt" BEFORE INSERT ON "Jobs" FOR EACH ROW
              WHEN (NEW."PatchAttempt" <> 1 OR NEW."Interruption" IS NOT NULL) EXECUTE FUNCTION fleeto_job_patch_attempt();

            CREATE OR REPLACE FUNCTION fleeto_job_patch_attempt_binding() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW."PatchAttempt" IS DISTINCT FROM OLD."PatchAttempt" THEN
                RAISE EXCEPTION 'job %: its attempt cannot be changed', OLD."Id" USING ERRCODE = 'insufficient_privilege';
              END IF;
              IF current_user IN ('fleeto_web', 'fleeto_workers', 'fleeto_signer') THEN
                RAISE EXCEPTION 'job %: only the gateway writes what interrupted it', OLD."Id" USING ERRCODE = 'insufficient_privilege';
              END IF;
              RETURN NEW;
            END $$;
            DROP TRIGGER IF EXISTS "TR_Jobs_PatchAttemptBinding" ON "Jobs";
            CREATE TRIGGER "TR_Jobs_PatchAttemptBinding" BEFORE UPDATE ON "Jobs" FOR EACH ROW
              WHEN (NEW."PatchAttempt" IS DISTINCT FROM OLD."PatchAttempt" OR NEW."Interruption" IS DISTINCT FROM OLD."Interruption")
              EXECUTE FUNCTION fleeto_job_patch_attempt_binding();
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Jobs_PatchDeploymentTargetId",
                table: "Jobs");

            migrationBuilder.AddColumn<DateTime>(
                name: "InterruptedAt",
                table: "PatchDeploymentTargets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Interruption",
                table: "Jobs",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PatchAttempt",
                table: "Jobs",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateIndex(
                name: "IX_PatchDeploymentTargets_InterruptedAt",
                table: "PatchDeploymentTargets",
                column: "InterruptedAt",
                filter: "\"InterruptedAt\" IS NOT NULL AND \"State\" = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_PatchDeploymentTargetId_PatchAttempt",
                table: "Jobs",
                columns: new[] { "PatchDeploymentTargetId", "PatchAttempt" },
                unique: true,
                filter: "\"PatchDeploymentTargetId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Jobs_PatchAttempt",
                table: "Jobs",
                sql: "\"PatchAttempt\" = 1 OR (\"PatchAttempt\" = 2 AND \"Type\" = 'PatchInstall')");

            migrationBuilder.Sql(SecondAttemptSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS "TR_Jobs_PatchAttempt" ON "Jobs";
                DROP TRIGGER IF EXISTS "TR_Jobs_PatchAttemptBinding" ON "Jobs";
                DROP FUNCTION IF EXISTS fleeto_job_patch_attempt();
                DROP FUNCTION IF EXISTS fleeto_job_patch_attempt_binding();
                """);

            migrationBuilder.DropIndex(
                name: "IX_PatchDeploymentTargets_InterruptedAt",
                table: "PatchDeploymentTargets");

            migrationBuilder.DropIndex(
                name: "IX_Jobs_PatchDeploymentTargetId_PatchAttempt",
                table: "Jobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Jobs_PatchAttempt",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "InterruptedAt",
                table: "PatchDeploymentTargets");

            migrationBuilder.DropColumn(
                name: "Interruption",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "PatchAttempt",
                table: "Jobs");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_PatchDeploymentTargetId",
                table: "Jobs",
                column: "PatchDeploymentTargetId",
                unique: true,
                filter: "\"PatchDeploymentTargetId\" IS NOT NULL");
        }
    }
}
