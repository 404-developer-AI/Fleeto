using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GatewayWriteLimits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "WebMayPlan",
                table: "PerfStatementSnapshots",
                type: "boolean",
                nullable: false,
                defaultValue: false);
            migrationBuilder.Sql(GatewayWriteLimitSql.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(GatewayWriteLimitSql.Down);
            migrationBuilder.Sql(TaskStepRetries.JobBindingSql);
            migrationBuilder.DropColumn(
                name: "WebMayPlan",
                table: "PerfStatementSnapshots");
        }
    }
}
