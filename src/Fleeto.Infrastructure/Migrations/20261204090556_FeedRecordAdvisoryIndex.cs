using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FeedRecordAdvisoryIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_VulnerabilityFeedRecords_Advisory",
                table: "VulnerabilityFeedRecords",
                columns: new[] { "Advisory", "PublishedAt" },
                filter: "\"Advisory\" IS NOT NULL AND \"PublishedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VulnerabilityFeedRecords_Advisory",
                table: "VulnerabilityFeedRecords");
        }
    }
}
