using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <summary>
    /// Postponing the restart after updates by Fleeto (0.9.0, PATCHING.md section 17): the postpone limit and texts of the restart notice per
    /// patch policy, the switch of a deployment by hand, and the wait of the restart per endpoint of a deployment. Expand only: every column
    /// is nullable or has a database default (no postponing for an existing policy, postponing allowed for a deployment), and a postponed
    /// restart is a bool next to Restart, never a new enum value, so the previous release keeps reading and inserting every row.
    /// </summary>
    public partial class RestartPostpone : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RebootMaxPostponeMinutes",
                table: "PatchPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "RebootNowLabel",
                table: "PatchPolicies",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RebootPostponeLabel",
                table: "PatchPolicies",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RebootTitle",
                table: "PatchPolicies",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RestartDueAt",
                table: "PatchDeploymentTargets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RestartPostponeLeftMinutes",
                table: "PatchDeploymentTargets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestartPostponed",
                table: "PatchDeploymentTargets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AllowRestartPostpone",
                table: "PatchDeployments",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PatchPolicies_RebootMaxPostponeMinutes",
                table: "PatchPolicies",
                sql: "\"RebootMaxPostponeMinutes\" BETWEEN 0 AND 1440");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PatchPolicies_RebootMaxPostponeMinutes",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "RebootMaxPostponeMinutes",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "RebootNowLabel",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "RebootPostponeLabel",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "RebootTitle",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "RestartDueAt",
                table: "PatchDeploymentTargets");

            migrationBuilder.DropColumn(
                name: "RestartPostponeLeftMinutes",
                table: "PatchDeploymentTargets");

            migrationBuilder.DropColumn(
                name: "RestartPostponed",
                table: "PatchDeploymentTargets");

            migrationBuilder.DropColumn(
                name: "AllowRestartPostpone",
                table: "PatchDeployments");
        }
    }
}
