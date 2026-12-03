using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IncidentLogTimeBounds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FirstLogAt",
                schema: "service",
                table: "IncidentEvidence",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastLogAt",
                schema: "service",
                table: "IncidentEvidence",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReceivedAt",
                schema: "service",
                table: "IncidentEvidence",
                type: "datetimeoffset",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FirstLogAt",
                schema: "service",
                table: "IncidentEvidence");

            migrationBuilder.DropColumn(
                name: "LastLogAt",
                schema: "service",
                table: "IncidentEvidence");

            migrationBuilder.DropColumn(
                name: "ReceivedAt",
                schema: "service",
                table: "IncidentEvidence");
        }
    }
}
