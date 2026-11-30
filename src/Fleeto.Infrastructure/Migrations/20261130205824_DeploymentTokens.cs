using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeploymentTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PendingApprovals",
                table: "NotificationChannels",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<DateTime>(
                name: "ExpiresAt",
                table: "EnrollmentTokens",
                type: "timestamp with time zone",
                nullable: true,
                oldClrType: typeof(DateTime),
                oldType: "timestamp with time zone");

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "EnrollmentTokens",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Standard");

            migrationBuilder.AddColumn<int>(
                name: "MaxPending",
                table: "EnrollmentTokens",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ApprovalNotifiedAt",
                table: "Endpoints",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApprovalState",
                table: "Endpoints",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Approved");

            migrationBuilder.AddColumn<DateTime>(
                name: "ApprovedAt",
                table: "Endpoints",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApprovedByName",
                table: "Endpoints",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ApprovedByUserId",
                table: "Endpoints",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "EnrolledWithTokenId",
                table: "Endpoints",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_EnrollmentTokens_Kind",
                table: "EnrollmentTokens",
                sql: "(\"Kind\" = 'Standard' AND \"ExpiresAt\" IS NOT NULL AND \"MaxPending\" IS NULL) OR (\"Kind\" = 'Deployment' AND \"MaxUses\" IS NULL AND \"EndpointId\" IS NULL AND \"MaxPending\" BETWEEN 1 AND 500)");

            migrationBuilder.CreateIndex(
                name: "IX_Endpoints_EnrolledWithTokenId",
                table: "Endpoints",
                column: "EnrolledWithTokenId",
                filter: "\"ApprovalState\" = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_Endpoints_Pending_EnrolledAt",
                table: "Endpoints",
                column: "EnrolledAt",
                filter: "\"ApprovalState\" = 'Pending'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Endpoints_PendingAgentOnly",
                table: "Endpoints",
                sql: "\"ApprovalState\" <> 'Pending' OR \"Tier\" = 'AgentOnly'");

            migrationBuilder.Sql(Data.EndpointApprovalSql.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Data.EndpointApprovalSql.Down);

            migrationBuilder.DropCheckConstraint(
                name: "CK_EnrollmentTokens_Kind",
                table: "EnrollmentTokens");

            migrationBuilder.DropIndex(
                name: "IX_Endpoints_EnrolledWithTokenId",
                table: "Endpoints");

            migrationBuilder.DropIndex(
                name: "IX_Endpoints_Pending_EnrolledAt",
                table: "Endpoints");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Endpoints_PendingAgentOnly",
                table: "Endpoints");

            migrationBuilder.DropColumn(
                name: "PendingApprovals",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "EnrollmentTokens");

            migrationBuilder.DropColumn(
                name: "MaxPending",
                table: "EnrollmentTokens");

            migrationBuilder.DropColumn(
                name: "ApprovalNotifiedAt",
                table: "Endpoints");

            migrationBuilder.DropColumn(
                name: "ApprovalState",
                table: "Endpoints");

            migrationBuilder.DropColumn(
                name: "ApprovedAt",
                table: "Endpoints");

            migrationBuilder.DropColumn(
                name: "ApprovedByName",
                table: "Endpoints");

            migrationBuilder.DropColumn(
                name: "ApprovedByUserId",
                table: "Endpoints");

            migrationBuilder.DropColumn(
                name: "EnrolledWithTokenId",
                table: "Endpoints");

            migrationBuilder.AlterColumn<DateTime>(
                name: "ExpiresAt",
                table: "EnrollmentTokens",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified),
                oldClrType: typeof(DateTime),
                oldType: "timestamp with time zone",
                oldNullable: true);
        }
    }
}
