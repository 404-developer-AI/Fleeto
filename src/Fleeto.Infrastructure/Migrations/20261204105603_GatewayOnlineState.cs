using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GatewayOnlineState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GatewayHeartbeats",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    BootId = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SweptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Agents = table.Column<int>(type: "integer", nullable: false),
                    Watchdogs = table.Column<int>(type: "integer", nullable: false),
                    PreviousBootId = table.Column<Guid>(type: "uuid", nullable: true),
                    PreviousSweptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PreviousAgents = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GatewayHeartbeats", x => x.Id);
                    table.CheckConstraint("CK_GatewayHeartbeats_Singleton", "\"Id\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "GatewayOutages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    Cause = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AlertsFrom = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConnectedBefore = table.Column<int>(type: "integer", nullable: false),
                    Endpoints = table.Column<int>(type: "integer", nullable: false),
                    Clients = table.Column<int>(type: "integer", nullable: false),
                    BootId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndedByBootId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GatewayOutages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GatewayOutages_EndedByBootId",
                table: "GatewayOutages",
                column: "EndedByBootId",
                unique: true,
                filter: "\"EndedByBootId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_GatewayOutages_StartedAt",
                table: "GatewayOutages",
                column: "StartedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GatewayHeartbeats");

            migrationBuilder.DropTable(
                name: "GatewayOutages");
        }
    }
}
