using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ServerRestartWarning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ServerWarningMinutes",
                table: "PatchPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 15);

            migrationBuilder.AddColumn<bool>(
                name: "WarnServerUsers",
                table: "PatchDeployments",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PatchPolicies_ServerWarningMinutes",
                table: "PatchPolicies",
                sql: "\"ServerWarningMinutes\" BETWEEN 5 AND 240");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PatchPolicies_ServerWarningMinutes",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "ServerWarningMinutes",
                table: "PatchPolicies");

            migrationBuilder.DropColumn(
                name: "WarnServerUsers",
                table: "PatchDeployments");
        }
    }
}
