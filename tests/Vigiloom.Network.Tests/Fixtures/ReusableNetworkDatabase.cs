using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Respawn;
using Respawn.Graph;
using Vigiloom.Operations.Persistence;
using Vigiloom.Network.Persistence;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Network.Tests.Fixtures;

/// <summary>Exclusive run-owned database for network tests that leave schema and migration seeds unchanged.</summary>
internal static class ReusableNetworkDatabase
{
    private static readonly ReusableSqlTestDatabase Pool = new((database, token) => InitializeAsync(database, false, token));
    private static readonly ReusableSqlTestDatabase SnapshotPool = new((database, token) => InitializeAsync(database, true, token));

    internal static Task ExecuteAsync(Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        ExecuteAsync(Pool, false, action, token);

    internal static Task ExecuteSnapshotAsync(Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        ExecuteAsync(SnapshotPool, true, action, token);

    private static Task ExecuteAsync(ReusableSqlTestDatabase pool, bool snapshotReads,
        Func<SqlTestDatabase, CancellationToken, Task> action, CancellationToken token) =>
        pool.ExecuteAsync(async (database, ct) =>
        {
            await using (SqlConnection connection = new(database.ConnectionString))
            {
                await connection.OpenAsync(ct);
                await ReadCommittedSnapshot.EnsureAsync(connection, snapshotReads, ct);
            }
            await action(database, ct);
        }, token);

    internal static async ValueTask DisposeAsync() => await Task.WhenAll(Pool.DisposeAsync().AsTask(), SnapshotPool.DisposeAsync().AsTask());

    private static async Task<Func<SqlConnection, CancellationToken, Task>> InitializeAsync(SqlTestDatabase database, bool snapshotReads, CancellationToken token)
    {
        await ReadCommittedSnapshot.ConfigureAsync(database, snapshotReads, token);
        DbContextOptions<ResourcesDbContext> resources = new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
        DbContextOptions<NetworkDbContext> network = new DbContextOptionsBuilder<NetworkDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "network")).Options;
        DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
        await using (ResourcesDbContext db = new(resources)) await db.Database.MigrateAsync(token);
        await using (NetworkDbContext db = new(network)) await db.Database.MigrateAsync(token);
        await using (OperationsDbContext db = new(operations)) await db.Database.MigrateAsync(token);
        await using SqlConnection initial = new(database.ConnectionString);
        await initial.OpenAsync(token);
        string seed = await ReadSeedAsync(initial, token);
        Respawner respawner = await Respawner.CreateAsync(initial, new RespawnerOptions
        {
            SchemasToInclude = ["resources", "network", "operations"],
            TablesToIgnore = [new Table("resources", "__EFMigrationsHistory"), new Table("network", "__EFMigrationsHistory"),
                new Table("operations", "__EFMigrationsHistory"), new Table("operations", "WorkerDiagnosticSlots")],
            CommandTimeout = 30
        });
        return async (connection, ct) =>
        {
            await ReadCommittedSnapshot.EnsureAsync(connection, snapshotReads, ct);
            if (await ReadSeedAsync(connection, ct) != seed)
                throw new InvalidOperationException("A reusable network test changed its preserved seed.");
            await respawner.ResetAsync(connection);
        };
    }

    private static async Task<string> ReadSeedAsync(SqlConnection connection, CancellationToken token)
    {
        await using SqlCommand command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = "SELECT (SELECT * FROM [operations].[WorkerDiagnosticSlots] ORDER BY [Slot] FOR JSON PATH, INCLUDE_NULL_VALUES)";
        return (string)(await command.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Cannot read network test seeds."));
    }
}
