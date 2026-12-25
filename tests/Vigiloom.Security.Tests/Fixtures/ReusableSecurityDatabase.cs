using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Respawn;
using Respawn.Graph;
using Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests.Fixtures;

/// <summary>Exclusively leases an owned database to security tests that do not change schema.</summary>
internal static class ReusableSecurityDatabase
{
    private static readonly ReusableSqlTestDatabase Pool = new(InitializeAsync);

    private static readonly ReusableSqlTestDatabase WorkPool = new(async (database, token) =>
    {
        await SecurityTestDatabase.InitializeAsync(database.ConnectionString, token);
        return await CreateResetAsync(database, ["security", "scheduling"], token);
    });

    internal static Task ExecuteWithSchedulingAsync(Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        WorkPool.ExecuteAsync(action, token);

    internal static Task ExecuteAsync(Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        Pool.ExecuteAsync(action, token);

    internal static Task DisposeAsync() => Task.WhenAll(Pool.DisposeAsync().AsTask(), WorkPool.DisposeAsync().AsTask());

    private static async Task<Func<SqlConnection, CancellationToken, Task>> InitializeAsync(SqlTestDatabase database, CancellationToken token)
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        await using (SecurityAnalysisDbContext db = new(options)) await db.Database.MigrateAsync(token);
        return await CreateResetAsync(database, ["security"], token);
    }

    private static async Task<Func<SqlConnection, CancellationToken, Task>> CreateResetAsync(
        SqlTestDatabase database, string[] schemas, CancellationToken token)
    {
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        Respawner respawner = await Respawner.CreateAsync(connection, new RespawnerOptions
        {
            SchemasToInclude = schemas,
            TablesToIgnore = schemas.Select(schema => new Table(schema, "__EFMigrationsHistory")).ToArray(),
            CommandTimeout = 30
        });
        return async (sql, _) => await respawner.ResetAsync(sql);
    }
}
