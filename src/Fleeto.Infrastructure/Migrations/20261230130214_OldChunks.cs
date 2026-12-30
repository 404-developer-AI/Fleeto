using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OldChunks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SizesJson",
                table: "VulnerabilityFeeds",
                type: "text",
                nullable: true);

            migrationBuilder.Sql(DatabaseRulesSql.OldChunksUp);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DatabaseRulesSql.OldChunksDown);

            migrationBuilder.DropColumn(
                name: "SizesJson",
                table: "VulnerabilityFeeds");
        }
    }
}
