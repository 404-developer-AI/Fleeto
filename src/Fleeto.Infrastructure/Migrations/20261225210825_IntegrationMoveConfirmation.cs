using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationMoveConfirmation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ClaimedByEndpointId",
                table: "IntegrationOperations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ConfirmedAt",
                table: "IntegrationOperations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConfirmedByName",
                table: "IntegrationOperations",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ConfirmedByUserId",
                table: "IntegrationOperations",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClaimedByEndpointId",
                table: "IntegrationOperations");

            migrationBuilder.DropColumn(
                name: "ConfirmedAt",
                table: "IntegrationOperations");

            migrationBuilder.DropColumn(
                name: "ConfirmedByName",
                table: "IntegrationOperations");

            migrationBuilder.DropColumn(
                name: "ConfirmedByUserId",
                table: "IntegrationOperations");
        }
    }
}
