using System;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleeto.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class EndpointMoveToClient : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "MovedFromClientId",
                table: "Endpoints",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql(EndpointMoveSql.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(EndpointMoveSql.Down);

            migrationBuilder.DropColumn(
                name: "MovedFromClientId",
                table: "Endpoints");
        }
    }
}
