using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Operations.Persistence;

internal sealed class CentralLogsDesignTimeFactory : IDesignTimeDbContextFactory<CentralLogsDbContext>
{
    public CentralLogsDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<CentralLogsDbContext>()
        .UseSqlServer("Server=(localdb)\\MSSQLLocalDB;Database=Vigiloom_Operations_Development;Integrated Security=true;Encrypt=false",
            sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options);
}
