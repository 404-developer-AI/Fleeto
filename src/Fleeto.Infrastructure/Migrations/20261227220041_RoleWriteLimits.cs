using System;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RoleWriteLimits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EnrolledKeys",
                columns: table => new
                {
                    KeyFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenId = table.Column<Guid>(type: "uuid", nullable: false),
                    EnrolledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EnrolledKeys", x => x.KeyFingerprint);
                    table.ForeignKey(
                        name: "FK_EnrolledKeys_Clients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "Clients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_EnrolledKeys_EnrollmentTokens_TokenId",
                        column: x => x.TokenId,
                        principalTable: "EnrollmentTokens",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SignedPatchRounds",
                columns: table => new
                {
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    EndpointId = table.Column<Guid>(type: "uuid", nullable: false),
                    PatchPolicyId = table.Column<Guid>(type: "uuid", nullable: false),
                    RoundAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FeatureUpdate = table.Column<bool>(type: "boolean", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    SignedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignedPatchRounds", x => x.JobId);
                    table.ForeignKey(
                        name: "FK_SignedPatchRounds_Endpoints_EndpointId_ClientId",
                        columns: x => new { x.EndpointId, x.ClientId },
                        principalTable: "Endpoints",
                        principalColumns: new[] { "Id", "ClientId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SignedTaskSteps",
                columns: table => new
                {
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    EndpointId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    StepId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetryId = table.Column<Guid>(type: "uuid", nullable: true),
                    SignedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignedTaskSteps", x => x.JobId);
                    table.ForeignKey(
                        name: "FK_SignedTaskSteps_Endpoints_EndpointId_ClientId",
                        columns: x => new { x.EndpointId, x.ClientId },
                        principalTable: "Endpoints",
                        principalColumns: new[] { "Id", "ClientId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SigningRequests_Configs",
                table: "SigningRequests",
                columns: new[] { "SubjectId", "CreatedAt" },
                filter: "\"Kind\" = 'AgentConfig'");

            migrationBuilder.CreateIndex(
                name: "IX_SigningRequests_Waited",
                table: "SigningRequests",
                columns: new[] { "CreatedAt", "Id" },
                filter: "\"State\" = 'Pending' AND \"Kind\" <> 'AgentConfig'");

            migrationBuilder.CreateIndex(
                name: "IX_EnrolledKeys_ClientId",
                table: "EnrolledKeys",
                column: "ClientId");

            migrationBuilder.CreateIndex(
                name: "IX_EnrolledKeys_TokenId",
                table: "EnrolledKeys",
                column: "TokenId");

            migrationBuilder.CreateIndex(
                name: "IX_SignedPatchRounds_EndpointId_ClientId",
                table: "SignedPatchRounds",
                columns: new[] { "EndpointId", "ClientId" });

            migrationBuilder.CreateIndex(
                name: "IX_SignedPatchRounds_EndpointId_PatchPolicyId_RoundAt_FeatureU~",
                table: "SignedPatchRounds",
                columns: new[] { "EndpointId", "PatchPolicyId", "RoundAt", "FeatureUpdate", "Attempt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SignedTaskSteps_EndpointId_ClientId",
                table: "SignedTaskSteps",
                columns: new[] { "EndpointId", "ClientId" });

            migrationBuilder.CreateIndex(
                name: "IX_SignedTaskSteps_EndpointId_TaskId_SignedAt",
                table: "SignedTaskSteps",
                columns: new[] { "EndpointId", "TaskId", "SignedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SignedTaskSteps_RetryId",
                table: "SignedTaskSteps",
                column: "RetryId",
                unique: true,
                filter: "\"RetryId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SignedTaskSteps_RunId_EndpointId",
                table: "SignedTaskSteps",
                columns: new[] { "RunId", "EndpointId" });

            migrationBuilder.Sql(RoleWriteLimitSql.Up);
            // Again, for the tables of this migration: what was signed for the old client stays behind.
            migrationBuilder.Sql(EndpointMoveSql.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RoleWriteLimitSql.Down);
            migrationBuilder.DropTable(
                name: "EnrolledKeys");

            migrationBuilder.DropTable(
                name: "SignedPatchRounds");

            migrationBuilder.DropTable(
                name: "SignedTaskSteps");

            migrationBuilder.DropIndex(
                name: "IX_SigningRequests_Configs",
                table: "SigningRequests");

            migrationBuilder.DropIndex(
                name: "IX_SigningRequests_Waited",
                table: "SigningRequests");
        }
    }
}
