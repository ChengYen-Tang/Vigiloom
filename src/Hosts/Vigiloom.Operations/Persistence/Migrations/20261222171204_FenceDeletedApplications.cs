using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222171204_FenceDeletedApplications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DeletedApplications",
            schema: "operations",
            columns: table => new
            {
                ServiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DeletedApplications", x => x.ServiceId);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM operations.DeletedApplications WITH (TABLOCKX,HOLDLOCK))
                THROW 51000, 'Cannot remove application deletion protection after history has been removed.', 1;
            """);

        migrationBuilder.DropTable(
            name: "DeletedApplications",
            schema: "operations");
    }
}
