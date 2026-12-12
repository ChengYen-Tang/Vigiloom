using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Observability.Persistence.Migrations;

/// <inheritdoc />
public partial class RelinkServiceSource : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => RecreateConstraint(migrationBuilder, ReferentialAction.Cascade);

    protected override void Down(MigrationBuilder migrationBuilder) => RecreateConstraint(migrationBuilder, ReferentialAction.NoAction);

    // Instances keep their IDs and history. Only the scope used to resolve future telemetry changes.
    private static void RecreateConstraint(MigrationBuilder migrationBuilder, ReferentialAction onUpdate)
    {
        const string name = "FK_Instances_Services_ServiceId_SourceScopeId";
        migrationBuilder.DropForeignKey(name, "Instances", "service");
        migrationBuilder.AddForeignKey(name: name, schema: "service", table: "Instances",
            columns: ["ServiceId", "SourceScopeId"], principalSchema: "service", principalTable: "Services",
            principalColumns: ["Id", "SourceId"], onUpdate: onUpdate, onDelete: ReferentialAction.Restrict);
    }
}
