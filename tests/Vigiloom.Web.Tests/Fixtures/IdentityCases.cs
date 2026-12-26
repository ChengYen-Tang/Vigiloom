extern alias IdentityHost;

using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Respawn;
using Respawn.Graph;
using Vigiloom.Testing.SqlServer;
using IdentityHost::Vigiloom.Identity.Persistence;

namespace Vigiloom.Web.Tests.Fixtures;

/// <summary>Reuse only the migrated schema. Hosts, users and clients belong to one case.</summary>
internal static class IdentityCases
{
    private static readonly ConcurrentStack<ReusableSqlTestDatabase> Available = new();

    internal static async Task ExecuteAsync(Func<IdentityTestService, CancellationToken, Task> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Available.TryPop(out ReusableSqlTestDatabase? lease))
            lease = new(InitializeAsync);
        try
        {
            await lease.ExecuteAsync(async (database, ct) =>
            {
                using IdentityTestService identity = await IdentityTestService.StartMigratedAsync(database.ConnectionString, ct);
                await action(identity, ct);
            }, token);
        }
        finally
        {
            Available.Push(lease);
        }
    }

    internal static Task DisposeAsync() => Task.WhenAll(Available.Select(lease => lease.DisposeAsync().AsTask()));

    private static async Task<Func<SqlConnection, CancellationToken, Task>> InitializeAsync(SqlTestDatabase database, CancellationToken token)
    {
        DbContextOptions<IdentityAccessDbContext> options = new DbContextOptionsBuilder<IdentityAccessDbContext>()
            .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "identity")).Options;
        await using (IdentityAccessDbContext db = new(options)) await db.Database.MigrateAsync(token);
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        Respawner reset = await Respawner.CreateAsync(connection, new RespawnerOptions
        {
            SchemasToInclude = ["identity"],
            TablesToIgnore = [new Table("identity", "__EFMigrationsHistory")],
            CommandTimeout = 30
        });
        return (sql, _) => reset.ResetAsync(sql);
    }
}
