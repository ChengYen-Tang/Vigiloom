using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Respawn;
using Respawn.Graph;
using Vigiloom.Operations.Persistence;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Fixtures;

/// <summary>Exclusively leases an owned database to security tests that do not change schema.</summary>
internal static class ReusableSecurityDatabase
{
    private static readonly ReusableSqlTestDatabase Pool = new(async (database, token) =>
    {
        await MigrateSecurityAsync(database, token);
        return await CreateResetAsync(database, ["security"], token);
    });

    private static readonly ReusableSqlTestDatabase WorkPool = new(async (database, token) =>
    {
        await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
        return await CreateResetAsync(database, ["security", "scheduling"], token);
    });

    private static readonly ReusableSqlTestDatabase AuditPool = new(async (database, token) =>
    {
        await MigrateSecurityAsync(database, token);
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
        await using (OperationsDbContext db = new(options)) await db.Database.MigrateAsync(token);
        return await CreateResetAsync(database, ["security", "operations"], token);
    });

    internal static Task ExecuteWithOperationsAsync(Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        AuditPool.ExecuteAsync(action, token);

    internal static Task ExecuteWithSchedulingAsync(Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        WorkPool.ExecuteAsync(action, token);

    internal static Task ExecuteAsync(Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        Pool.ExecuteAsync(action, token);

    internal static Task DisposeAsync() =>
        Task.WhenAll(Pool.DisposeAsync().AsTask(), WorkPool.DisposeAsync().AsTask(), AuditPool.DisposeAsync().AsTask());

    private static async Task MigrateSecurityAsync(SqlTestDatabase database, CancellationToken token)
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        await using SecurityAnalysisDbContext db = new(options);
        await db.Database.MigrateAsync(token);
    }

    private static async Task<Func<SqlConnection, CancellationToken, Task>> CreateResetAsync(
        SqlTestDatabase database, string[] schemas, CancellationToken token)
    {
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        List<Table> preserved = [.. schemas.Select(schema => new Table(schema, "__EFMigrationsHistory"))];
        string? slots = null;
        if (schemas.Contains("operations"))
        {
            preserved.Add(new Table("operations", "WorkerDiagnosticSlots"));
            slots = await ReadSlotsAsync(connection, token);
        }
        Respawner respawner = await Respawner.CreateAsync(connection, new RespawnerOptions
        {
            SchemasToInclude = schemas,
            TablesToIgnore = [.. preserved],
            CommandTimeout = 30
        });
        return async (sql, ct) =>
        {
            if (slots is not null && slots != await ReadSlotsAsync(sql, ct))
                throw new InvalidOperationException("A security test changed the operations seed.");
            await respawner.ResetAsync(sql);
        };
    }

    private static async Task<string> ReadSlotsAsync(SqlConnection connection, CancellationToken token)
    {
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT * FROM operations.WorkerDiagnosticSlots ORDER BY Slot FOR JSON PATH, INCLUDE_NULL_VALUES)";
        return (string)(await command.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing operations seed."));
    }
}
