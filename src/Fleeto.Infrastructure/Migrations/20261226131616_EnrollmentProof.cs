using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <summary>
    /// Limits what a compromised gateway can do with an enrollment and with the class of an endpoint. A token of the second format has a
    /// public key: the agent signs with the secret and never sends it. A token without one is of the first format. The gateway stores the
    /// class an agent reports in ReportedClass; DetectedClass, which decides the policy that applies, is written by fleeto-signer when the
    /// endpoint enrolls and no longer changes by what the gateway writes. Expand/contract: the previous release writes DetectedClass from
    /// the gateway on every connection, so the trigger does not refuse it but moves the value to ReportedClass.
    /// </summary>
    public partial class EnrollmentProof : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "PublicKey",
                table: "EnrollmentTokens",
                type: "bytea",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReportedClass",
                table: "Endpoints",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.Sql("""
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
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION fleeto_endpoint_gateway_columns() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE
                  gateway_columns CONSTANT text[] := ARRAY[
                    'AgentVersion', 'AppliedConfigVersion', 'Architecture', 'DetectedClass', 'Hostname', 'IsOnline', 'LastSeenAt',
                    'OsName', 'OsPlatform', 'OsVersion', 'PublicIpAddress', 'PublicIpSeenAt', 'SignedInUsersAt', 'SignedInUsersJson',
                    'UpdatedAt', 'WatchdogLastSeenAt', 'WatchdogOnline', 'WatchdogVersion'];
                BEGIN
                  IF current_user = 'fleeto_gateway' THEN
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
                """);

            migrationBuilder.DropColumn(
                name: "PublicKey",
                table: "EnrollmentTokens");

            migrationBuilder.DropColumn(
                name: "ReportedClass",
                table: "Endpoints");
        }
    }
}
