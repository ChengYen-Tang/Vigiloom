using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vigiloom.Operations.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CompressTimelineRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX [PK_TimelineRecords] ON [operations].[TimelineRecords] REBUILD WITH (DATA_COMPRESSION = PAGE)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER INDEX [PK_TimelineRecords] ON [operations].[TimelineRecords] REBUILD WITH (DATA_COMPRESSION = NONE)");
        }
    }
}
