using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SecurityIncidentNotified : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NotifiedAt",
                table: "SecurityIncidents",
                type: "timestamp with time zone",
                nullable: true);

            // Incidents that are open now: announced, except an attack Fleeto handled by itself, so their end is announced as before.
            migrationBuilder.Sql("""
                UPDATE "SecurityIncidents" SET "NotifiedAt" = "OpenedAt"
                WHERE "ResolvedAt" IS NULL AND NOT ("BlockedUntil" IS NOT NULL AND "Kind" IN ('Scanner', 'Enumeration', 'RateLimitFlood', 'AgentPortAttack'));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NotifiedAt",
                table: "SecurityIncidents");
        }
    }
}
