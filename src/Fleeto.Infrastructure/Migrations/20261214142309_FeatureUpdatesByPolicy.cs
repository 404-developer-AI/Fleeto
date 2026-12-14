using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FeatureUpdatesByPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PatchDeployments_ClientId_PatchPolicyId_RoundAt",
                table: "PatchDeployments");

            migrationBuilder.AddColumn<int>(
                name: "FeatureUpdateDelayDays",
                table: "PatchPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<string>(
                name: "FeatureUpdateMaxVersion",
                table: "PatchPolicies",
                type: "character varying(4)",
                maxLength: 4,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "FeatureUpdate",
                table: "PatchDeployments",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ReleasedOn",
                table: "EndOfLifeReleases",
                type: "date",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PatchPolicies_FeatureUpdateDelayDays",
                table: "PatchPolicies",
                sql: "\"FeatureUpdateDelayDays\" BETWEEN 0 AND 365");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PatchPolicies_FeatureUpdateMaxVersion",
                table: "PatchPolicies",
                sql: "\"FeatureUpdateMaxVersion\" ~ '^[0-9]{2}H[12]$'");

            migrationBuilder.CreateIndex(
                name: "IX_PatchDeployments_ClientId_PatchPolicyId_RoundAt_FeatureUpda~",
                table: "PatchDeployments",
                columns: new[] { "ClientId", "PatchPolicyId", "RoundAt", "FeatureUpdate" },
                unique: true,
                filter: "\"RoundAt\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PatchDeployments_FeatureUpdate",
                table: "PatchDeployments",
                sql: "NOT \"FeatureUpdate\" OR (\"Engine\" = 'Fleeto' AND \"Scope\" = 'PatchPolicy' AND \"RoundAt\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PatchPolicies_FeatureUpdateDelayDays",
                table: "PatchPolicies");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PatchPolicies_FeatureUpdateMaxVersion",
                table: "PatchPolicies");

            migrationBuilder.DropIndex(
                name: "IX_PatchDeployments_ClientId_PatchPolicyId_RoundAt_FeatureUpda~",
                table: "PatchDeployments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PatchDeployments_FeatureUpdate",
                table: "PatchDeployments");

            migrationBuilder.DropColumn(
                name: "FeatureUpdateDelayDays",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "FeatureUpdateMaxVersion",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "FeatureUpdate",
                table: "PatchDeployments");

            migrationBuilder.DropColumn(
                name: "ReleasedOn",
                table: "EndOfLifeReleases");

            migrationBuilder.CreateIndex(
                name: "IX_PatchDeployments_ClientId_PatchPolicyId_RoundAt",
                table: "PatchDeployments",
                columns: new[] { "ClientId", "PatchPolicyId", "RoundAt" },
                unique: true,
                filter: "\"RoundAt\" IS NOT NULL");
        }
    }
}
