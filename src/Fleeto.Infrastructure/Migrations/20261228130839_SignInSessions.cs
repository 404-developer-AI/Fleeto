using System;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SignInSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SignInSessionId",
                table: "RemoteSessionParticipants",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SignInSessionId",
                table: "RemoteSessionClaims",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EndedSignInSessions",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EndedSignInSessions", x => x.SessionId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EndedSignInSessions_EndedAt",
                table: "EndedSignInSessions",
                column: "EndedAt");

            // The move of an endpoint clears a maintenance period that ran out.
            migrationBuilder.Sql(EndpointMoveSql.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EndedSignInSessions");

            migrationBuilder.DropColumn(
                name: "SignInSessionId",
                table: "RemoteSessionParticipants");

            migrationBuilder.DropColumn(
                name: "SignInSessionId",
                table: "RemoteSessionClaims");
        }
    }
}
