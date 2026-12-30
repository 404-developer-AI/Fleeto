using System;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class WorkersAndFeeds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DataDate",
                table: "VulnerabilityFeeds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StartAttemptedAt",
                table: "PatchDeployments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemovalRequestedAt",
                table: "Integrations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RemovalRequestedByName",
                table: "Integrations",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AgentInstallerConfirmedAt",
                table: "IntegrationMappings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentInstallerConfirmedByName",
                table: "IntegrationMappings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentInstallerConfirmedSha256",
                table: "IntegrationMappings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PatchReadAt",
                table: "IntegrationMappings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PatchReadError",
                table: "IntegrationMappings",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PatchReadFailingSince",
                table: "IntegrationMappings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CreateStartedAt",
                table: "IntegrationAutomations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemovalFailedAt",
                table: "IntegrationAutomations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NotChecked",
                table: "EndpointVulnerabilitySummaries",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DetailAttemptedAt",
                table: "EndpointPatchStates",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql(RoleWriteLimitSql.AdminDecisionsUp);
            migrationBuilder.Sql(RoleWriteLimitSql.Settings);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RoleWriteLimitSql.SettingsDown);
            migrationBuilder.Sql(RoleWriteLimitSql.AdminDecisionsDown);

            migrationBuilder.DropColumn(
                name: "DataDate",
                table: "VulnerabilityFeeds");

            migrationBuilder.DropColumn(
                name: "StartAttemptedAt",
                table: "PatchDeployments");

            migrationBuilder.DropColumn(
                name: "RemovalRequestedAt",
                table: "Integrations");

            migrationBuilder.DropColumn(
                name: "RemovalRequestedByName",
                table: "Integrations");

            migrationBuilder.DropColumn(
                name: "AgentInstallerConfirmedAt",
                table: "IntegrationMappings");

            migrationBuilder.DropColumn(
                name: "AgentInstallerConfirmedByName",
                table: "IntegrationMappings");

            migrationBuilder.DropColumn(
                name: "AgentInstallerConfirmedSha256",
                table: "IntegrationMappings");

            migrationBuilder.DropColumn(
                name: "PatchReadAt",
                table: "IntegrationMappings");

            migrationBuilder.DropColumn(
                name: "PatchReadError",
                table: "IntegrationMappings");

            migrationBuilder.DropColumn(
                name: "PatchReadFailingSince",
                table: "IntegrationMappings");

            migrationBuilder.DropColumn(
                name: "CreateStartedAt",
                table: "IntegrationAutomations");

            migrationBuilder.DropColumn(
                name: "RemovalFailedAt",
                table: "IntegrationAutomations");

            migrationBuilder.DropColumn(
                name: "NotChecked",
                table: "EndpointVulnerabilitySummaries");

            migrationBuilder.DropColumn(
                name: "DetailAttemptedAt",
                table: "EndpointPatchStates");
        }
    }
}
