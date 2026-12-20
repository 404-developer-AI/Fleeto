using System;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class StatusPages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StatusPages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Language = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    TimeZone = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Path = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusPages", x => x.Id);
                    table.CheckConstraint("CK_StatusPages_Deleted", "\"DeletedAt\" IS NULL OR \"PublishedAt\" IS NULL");
                    table.CheckConstraint("CK_StatusPages_Path", "(\"ClientId\" IS NULL) = (\"Path\" = '')");
                    table.ForeignKey(
                        name: "FK_StatusPages_Clients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "Clients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusSigningKeys",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PublicKey = table.Column<byte[]>(type: "bytea", nullable: false),
                    EncryptedPrivateKey = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RetiredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusSigningKeys", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StatusComponents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StatusPageId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    DownRule = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    AddedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RemovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusComponents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StatusComponents_StatusPages_StatusPageId",
                        column: x => x.StatusPageId,
                        principalTable: "StatusPages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusComponentDays",
                columns: table => new
                {
                    StatusComponentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    Working = table.Column<int>(type: "integer", nullable: false),
                    Degraded = table.Column<int>(type: "integer", nullable: false),
                    Down = table.Column<int>(type: "integer", nullable: false),
                    Maintenance = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusComponentDays", x => new { x.StatusComponentId, x.Day });
                    table.ForeignKey(
                        name: "FK_StatusComponentDays_StatusComponents_StatusComponentId",
                        column: x => x.StatusComponentId,
                        principalTable: "StatusComponents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusComponentEndpoints",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StatusComponentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    EndpointId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckDefinitionId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusComponentEndpoints", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StatusComponentEndpoints_CheckDefinitions_CheckDefinitionId",
                        column: x => x.CheckDefinitionId,
                        principalTable: "CheckDefinitions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_StatusComponentEndpoints_Endpoints_EndpointId_ClientId",
                        columns: x => new { x.EndpointId, x.ClientId },
                        principalTable: "Endpoints",
                        principalColumns: new[] { "Id", "ClientId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_StatusComponentEndpoints_StatusComponents_StatusComponentId",
                        column: x => x.StatusComponentId,
                        principalTable: "StatusComponents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StatusPageId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    StatusComponentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    StartsAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndsAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CorrectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CorrectedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CorrectionComment = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusEvents", x => x.Id);
                    table.CheckConstraint("CK_StatusEvents_Correction", "\"CorrectedAt\" IS NULL OR (\"Kind\" = 'Incident' AND \"EndsAt\" IS NOT NULL AND (\"CorrectedByUserId\" IS NOT NULL OR \"CreatedByUserId\" IS NULL) AND \"CorrectionComment\" IS NOT NULL)");
                    table.CheckConstraint("CK_StatusEvents_Maintenance", "\"Kind\" <> 'Maintenance' OR \"EndsAt\" IS NOT NULL");
                    table.CheckConstraint("CK_StatusEvents_Order", "\"EndsAt\" IS NULL OR \"EndsAt\" >= \"StartsAt\"");
                    table.ForeignKey(
                        name: "FK_StatusEvents_StatusComponents_StatusComponentId",
                        column: x => x.StatusComponentId,
                        principalTable: "StatusComponents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_StatusEvents_StatusPages_StatusPageId",
                        column: x => x.StatusPageId,
                        principalTable: "StatusPages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusPeriods",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    StatusComponentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusPeriods", x => x.Id);
                    table.CheckConstraint("CK_StatusPeriods_Order", "\"EndedAt\" IS NULL OR \"EndedAt\" >= \"StartedAt\"");
                    table.ForeignKey(
                        name: "FK_StatusPeriods_StatusComponents_StatusComponentId",
                        column: x => x.StatusComponentId,
                        principalTable: "StatusComponents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusTargets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StatusComponentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Address = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Port = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusTargets", x => x.Id);
                    table.CheckConstraint("CK_StatusTargets_Port", "CASE WHEN \"Kind\" = 'Tcp' THEN \"Port\" IS NOT NULL AND \"Port\" BETWEEN 1 AND 65535 ELSE \"Port\" IS NULL END");
                    table.ForeignKey(
                        name: "FK_StatusTargets_StatusComponents_StatusComponentId",
                        column: x => x.StatusComponentId,
                        principalTable: "StatusComponents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusEventTexts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StatusEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    Text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    WrittenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WrittenByUserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusEventTexts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StatusEventTexts_StatusEvents_StatusEventId",
                        column: x => x.StatusEventId,
                        principalTable: "StatusEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StatusTargetPeriods",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    StatusTargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: true),
                    Place = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Up = table.Column<bool>(type: "boolean", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastMeasuredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FailedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    StatusCode = table.Column<int>(type: "integer", nullable: true),
                    ResponseMilliseconds = table.Column<int>(type: "integer", nullable: true),
                    CertificateExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatusTargetPeriods", x => x.Id);
                    table.CheckConstraint("CK_StatusTargetPeriods_Order", "\"LastMeasuredAt\" >= \"StartedAt\"");
                    table.ForeignKey(
                        name: "FK_StatusTargetPeriods_StatusTargets_StatusTargetId",
                        column: x => x.StatusTargetId,
                        principalTable: "StatusTargets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StatusComponentEndpoints_CheckDefinitionId",
                table: "StatusComponentEndpoints",
                column: "CheckDefinitionId");

            migrationBuilder.CreateIndex(
                name: "IX_StatusComponentEndpoints_EndpointId_ClientId",
                table: "StatusComponentEndpoints",
                columns: new[] { "EndpointId", "ClientId" });

            migrationBuilder.CreateIndex(
                name: "IX_StatusComponentEndpoints_StatusComponentId_EndpointId_Check~",
                table: "StatusComponentEndpoints",
                columns: new[] { "StatusComponentId", "EndpointId", "CheckDefinitionId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_StatusComponents_StatusPageId_Position",
                table: "StatusComponents",
                columns: new[] { "StatusPageId", "Position" });

            migrationBuilder.CreateIndex(
                name: "IX_StatusEvents_OpenIncident",
                table: "StatusEvents",
                column: "StatusComponentId",
                unique: true,
                filter: "\"Kind\" = 'Incident' AND \"EndsAt\" IS NULL AND \"CreatedByUserId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StatusEvents_StatusPageId_StartsAt",
                table: "StatusEvents",
                columns: new[] { "StatusPageId", "StartsAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StatusEventTexts_StatusEventId_WrittenAt",
                table: "StatusEventTexts",
                columns: new[] { "StatusEventId", "WrittenAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StatusPages_Open",
                table: "StatusPages",
                column: "ClientId",
                unique: true,
                filter: "\"DeletedAt\" IS NULL")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_StatusPages_Path",
                table: "StatusPages",
                column: "Path",
                unique: true,
                filter: "\"Path\" <> ''");

            migrationBuilder.CreateIndex(
                name: "IX_StatusPeriods_Open",
                table: "StatusPeriods",
                column: "StatusComponentId",
                unique: true,
                filter: "\"EndedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StatusPeriods_StatusComponentId_StartedAt",
                table: "StatusPeriods",
                columns: new[] { "StatusComponentId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StatusTargetPeriods_StatusTargetId_Place_StartedAt",
                table: "StatusTargetPeriods",
                columns: new[] { "StatusTargetId", "Place", "StartedAt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StatusTargets_StatusComponentId",
                table: "StatusTargets",
                column: "StatusComponentId");

            migrationBuilder.Sql(StatusPageSql.Up);
            // The endpoints behind a component leave it when they move to another client: the function learns the table.
            migrationBuilder.Sql(EndpointMoveSql.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(StatusPageSql.Down);

            migrationBuilder.DropTable(
                name: "StatusComponentDays");

            migrationBuilder.DropTable(
                name: "StatusComponentEndpoints");

            migrationBuilder.DropTable(
                name: "StatusEventTexts");

            migrationBuilder.DropTable(
                name: "StatusPeriods");

            migrationBuilder.DropTable(
                name: "StatusSigningKeys");

            migrationBuilder.DropTable(
                name: "StatusTargetPeriods");

            migrationBuilder.DropTable(
                name: "StatusEvents");

            migrationBuilder.DropTable(
                name: "StatusTargets");

            migrationBuilder.DropTable(
                name: "StatusComponents");

            migrationBuilder.DropTable(
                name: "StatusPages");
        }
    }
}
