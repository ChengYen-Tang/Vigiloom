using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Identity.Persistence;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Network.Persistence;
using Vigiloom.Observability.Persistence;
using Vigiloom.Operations.Persistence;
using Vigiloom.Resources.Persistence;
using Vigiloom.Security.Persistence;

await RunAsync(args);

static async Task RunAsync(string[] args)
{
    if (args is ["fresh-install"])
    {
        foreach (var initialService in new[] { "identity", "resources", "network", "host-observations", "observability", "operations", "security", "scheduling" })
            await RunAsync([$"initialize-{initialService}"]);
        return;
    }
    if (args is ["recover-admin", var account])
    {
        await Vigiloom.Migrator.Recovery.LocalRecoveryCommand.RunAsync(account);
        return;
    }
if (args.Length is < 1 or > 2) throw new ArgumentException("Specify initialize-<service>, migrate-<service>, or initialize-scheduling. Use --dedicated only when migrating a dedicated Security database.");
var command = args[0];
var dedicated = args.Length == 2 && args[1] == "--dedicated";
if (args.Length == 2 && (!dedicated || command != "migrate-security")) throw new ArgumentException("--dedicated is only valid for migrate-security.");
var copy = command.StartsWith("migrate-", StringComparison.Ordinal);
var initialize = command.StartsWith("initialize-", StringComparison.Ordinal);
if (!copy && !initialize) throw new ArgumentException("Unknown database command.");
var service = command[(command.IndexOf('-') + 1)..];
var targetVariable = service switch
{
    "identity" => "VIGILOOM_IDENTITY_SQL_CONNECTION",
    "resources" => "VIGILOOM_RESOURCES_SQL_CONNECTION",
    "network" => "VIGILOOM_NETWORK_SQL_CONNECTION",
    "host-observations" => "VIGILOOM_HOST_SQL_CONNECTION",
    "observability" => "VIGILOOM_OBSERVABILITY_SQL_CONNECTION",
    "operations" => "VIGILOOM_OPERATIONS_SQL_CONNECTION",
    "security" => "VIGILOOM_SECURITY_SQL_CONNECTION",
    "scheduling" when !copy => "VIGILOOM_SCHEDULING_SQL_CONNECTION",
    _ => throw new ArgumentException("Unknown database service.")
};
var target = Environment.GetEnvironmentVariable(targetVariable) ?? throw new InvalidOperationException($"Set {targetVariable} to an existing database.");
var source = copy ? Environment.GetEnvironmentVariable("VIGILOOM_MIGRATION_SQL_CONNECTION")
    ?? throw new InvalidOperationException("Set VIGILOOM_MIGRATION_SQL_CONNECTION to the source database.") : null;
SqlTableDataMigration.ValidateTarget(target);
if (source is not null) SqlTableDataMigration.ValidateConnections(source, target);
await using (var connection = new SqlConnection(target))
{
    await connection.OpenAsync();
    await using var compatibility = new SqlCommand("SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()", connection);
    var level = Convert.ToInt32(await compatibility.ExecuteScalarAsync());
    if (level < SqlServerRegistration.CompatibilityLevel)
        throw new InvalidOperationException($"Database compatibility level {level} is below the required {SqlServerRegistration.CompatibilityLevel}.");
}

if (service != "identity") await MigrateAsync<SchedulingDbContext>(target, "scheduling");
switch (service)
{
    case "identity":
        var identity = Factory<IdentityAccessDbContext>(target, "identity");
        await using (var db = await identity.CreateDbContextAsync()) await db.Database.MigrateAsync();
        if (source is not null) await IdentityDataMigration.CopyAsync(source, target);
        await RoleInitializer.InitializeAsync(identity, CancellationToken.None);
        break;
    case "resources":
        await MigrateAsync<ResourcesDbContext>(target, "resources");
        await MigrateAsync<ResourceDeploymentLinksDbContext>(target, "resources", ResourceDeploymentLinksDbContext.MigrationHistory);
        if (source is not null) await ResourcesDataMigration.CopyAsync(source, target);
        break;
    case "network":
        await MigrateAsync<NetworkDbContext>(target, "network");
        if (source is not null) await NetworkDataMigration.CopyAsync(source, target);
        break;
    case "host-observations":
        var host = Factory<HostMonitoringDbContext>(target, "agent", HostMonitoringDbContext.MigrationHistory);
        await using (var db = await host.CreateDbContextAsync())
        {
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
            await db.Database.MigrateAsync();
        }
        if (source is not null) await HostMonitoringDataMigration.CopyAsync(source, target);
        else await HostMonitoringDataMigration.InitializeFreshAsync(host);
        break;
    case "observability":
        await MigrateAsync<ServiceObservabilityDbContext>(target, "service");
        await MigrateAsync<LogAdmissionDbContext>(target, "logquota");
        if (source is not null) await ObservabilityDataMigration.CopyAsync(source, target);
        break;
    case "operations":
        await MigrateAsync<OperationsDbContext>(target, "operations");
        await MigrateAsync<LogAdmissionDbContext>(target, "logquota");
        await MigrateAsync<CentralLogsDbContext>(target, "logs", "__EFMigrationsHistory_CentralLogs");
        if (source is not null) await OperationsDataMigration.CopyAsync(source, target, securityLogQueue: Environment.GetEnvironmentVariable("Work__SecurityLogQueue") ?? "vigiloom.security.logs");
        break;
    case "security":
        await MigrateAsync<SecurityAnalysisDbContext>(target, "security");
        if (source is not null) await SecurityDataMigration.CopyAsync(source, target, dedicated);
        break;
    case "scheduling":
        var storage = new SqlServerStorage(target, SchedulingRegistration.StorageOptions(prepareSchema: true));
        using (storage.GetConnection()) { }
        break;
}
Console.WriteLine(source is null ? $"{service} schema initialized." : $"{service} data migrated.");

}

static PooledDbContextFactory<T> Factory<T>(string connection, string schema, string history = "__EFMigrationsHistory") where T : DbContext
{
    var options = new DbContextOptionsBuilder<T>().UseSqlServer(connection,
        sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel).MigrationsHistoryTable(history, schema)).Options;
    return new PooledDbContextFactory<T>(options);
}
static async Task MigrateAsync<T>(string connection, string schema, string history = "__EFMigrationsHistory") where T : DbContext
{
    await using var db = await Factory<T>(connection, schema, history).CreateDbContextAsync();
    if (typeof(T) == typeof(ServiceObservabilityDbContext) || typeof(T) == typeof(OperationsDbContext))
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
    await db.Database.MigrateAsync();
}
