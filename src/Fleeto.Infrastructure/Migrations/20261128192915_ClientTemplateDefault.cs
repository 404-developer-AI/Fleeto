using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <summary>
    /// The default client template (0.9.0): the one the New client dialog chooses first, at most one per instance (unique partial
    /// index). Expand only: the column has a database default, so the previous release, which does not know it, keeps inserting
    /// client templates. No template becomes the default by itself.
    /// </summary>
    public partial class ClientTemplateDefault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsDefault",
                table: "ClientTemplates",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_ClientTemplates_IsDefault",
                table: "ClientTemplates",
                column: "IsDefault",
                unique: true,
                filter: "\"IsDefault\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ClientTemplates_IsDefault",
                table: "ClientTemplates");

            migrationBuilder.DropColumn(
                name: "IsDefault",
                table: "ClientTemplates");
        }
    }
}
