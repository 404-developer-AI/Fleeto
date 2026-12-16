using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SuccessesBeforeResolve : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveOk",
                table: "CheckStates",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SuccessesBeforeResolve",
                table: "CheckDefinitions",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddCheckConstraint(
                name: "CK_CheckDefinitions_SuccessesBeforeResolve",
                table: "CheckDefinitions",
                sql: "\"SuccessesBeforeResolve\" BETWEEN 1 AND 100");

            // CPU, memory and disk space hover around a threshold and are measured often: three OK results in a row before their
            // alert resolves, as a new check of these types gets (CheckCatalog.DefaultSuccessesBeforeResolve). Every other check keeps
            // resolving at the first OK result. The previous release ignores the column, so an image rollback still works.
            migrationBuilder.Sql("""
                UPDATE "CheckDefinitions" SET "SuccessesBeforeResolve" = 3
                WHERE "Type" IN ('CpuUsage', 'MemoryUsage', 'DiskFree');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CheckDefinitions_SuccessesBeforeResolve",
                table: "CheckDefinitions");

            migrationBuilder.DropColumn(
                name: "ConsecutiveOk",
                table: "CheckStates");

            migrationBuilder.DropColumn(
                name: "SuccessesBeforeResolve",
                table: "CheckDefinitions");
        }
    }
}
