using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Vigiloom.Infrastructure.Scheduling.Persistence.Migrations;

[DbContext(typeof(SchedulingDbContext))]
[Migration("20261222160000_CheckPendingWork")]
public sealed class CheckPendingWork : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM scheduling.Outbox WHERE MessageType = N'temporal.service-work' AND State IN (0, 1))
                THROW 51001, 'Pending legacy work. Drain the previous dispatchers and workflows before upgrading.', 1;
            """);

    protected override void Down(MigrationBuilder migrationBuilder) { }
}
