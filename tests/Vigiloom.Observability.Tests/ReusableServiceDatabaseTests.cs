using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;

namespace Vigiloom.Observability.Tests;

[TestClass]
[DoNotParallelize]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ReusableServiceDatabaseTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reset_CasesAreIndependentInEitherOrder(bool reverse)
    {
        string[] names = ["first", "second", "third"];
        if (reverse) Array.Reverse(names);
        foreach (string? name in names)
            await ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
            {
                await using ServiceObservabilityDbContext db = Open(database.ConnectionString);
                Assert.AreEqual(0, await db.Services.CountAsync(token));
                db.Services.Add(MonitoredService.FromResource(Guid.CreateVersion7(), false, name!, "prod", "Test", DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }, context.CancellationToken);
        await AssertEmptyAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadModes_UseSeparateDatabasesAndResetInEitherOrder(bool reverse)
    {
        bool[] modes = reverse ? [true, false, true, false] : [false, true, false, true];
        Dictionary<bool, string>? names = new();
        foreach (bool mode in modes)
            await ReusableServiceDatabase.ExecuteForReadModeAsync(async (database, token) =>
            {
                if (!names.TryAdd(mode, database.DatabaseName)) Assert.AreEqual(names[mode], database.DatabaseName);
                await using (SqlConnection connection = new(database.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using SqlCommand command = connection.CreateCommand();
                    command.CommandText = "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()";
                    Assert.AreEqual(mode, await command.ExecuteScalarAsync(token));
                }
                await using ServiceObservabilityDbContext db = Open(database.ConnectionString);
                Assert.AreEqual(0, await db.Services.CountAsync(token));
                db.Services.Add(MonitoredService.FromResource(Guid.CreateVersion7(), false, "source"!, "prod", "Test", DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }, mode, context.CancellationToken);
        Assert.AreNotEqual(names[false], names[true]);
    }

    [TestMethod]
    public async Task ChangedSnapshotMode_DiscardsDatabase()
    {
        string? rejected = null;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReusableServiceDatabase.ExecuteForReadModeAsync(async (database, token) =>
        {
            rejected = database.DatabaseName;
            SqlConnectionStringBuilder master = new(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
            await using SqlConnection connection = new(master.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = $"ALTER DATABASE [{database.DatabaseName}] SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE";
            await command.ExecuteNonQueryAsync(token);
        }, true, context.CancellationToken));
        await ReusableServiceDatabase.ExecuteForReadModeAsync((database, _) =>
        {
            Assert.AreNotEqual(rejected, database.DatabaseName);
            return Task.CompletedTask;
        }, true, context.CancellationToken);
    }

    [TestMethod]
    public async Task FailedAndCancelledCases_AreReset()
    {
        using CancellationTokenSource cancelled = new();
        await Assert.ThrowsAsync<OperationCanceledException>(() => ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            await using ServiceObservabilityDbContext db = Open(database.ConnectionString);
            db.Services.Add(MonitoredService.FromResource(Guid.CreateVersion7(), false, "cancelled"!, "prod", "Test", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(token);
            cancelled.Cancel();
            token.ThrowIfCancellationRequested();
        }, cancelled.Token));
        await AssertEmptyAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            await using ServiceObservabilityDbContext db = Open(database.ConnectionString);
            db.Services.Add(MonitoredService.FromResource(Guid.CreateVersion7(), false, "failed"!, "prod", "Test", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(token);
            throw new InvalidOperationException("Expected failure");
        }, context.CancellationToken));
        await AssertEmptyAsync();
    }

    [TestMethod]
    public async Task OperationsAudit_IsResetAndSeedsArePreserved()
    {
        for (int pass = 0; pass < 2; pass++)
            await ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
            {
                await using SqlConnection connection = new(database.ConnectionString);
                await connection.OpenAsync(token);
                await using SqlCommand command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM [operations].[AuditEvents]";
                Assert.AreEqual(0, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
                command.CommandText = "SELECT COUNT(*) FROM [operations].[WorkerDiagnosticSlots]";
                Assert.AreEqual(64, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
                command.CommandText = "SELECT COUNT(*) FROM [operations].[__EFMigrationsHistory]";
                Assert.IsGreaterThan(0, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
                command.CommandText = "INSERT INTO [operations].[AuditEvents] ([ActorId],[ResourceId],[OccurredAt],[Kind],[Details]) VALUES (@id,@id,SYSUTCDATETIME(),1,N'{}')";
                command.Parameters.AddWithValue("@id", Guid.CreateVersion7());
                Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
            }, context.CancellationToken);
    }

    [TestMethod]
    public async Task ChangedOperationsSeed_DiscardsDatabase()
    {
        string? prior = null;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            prior = database.DatabaseName;
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE [operations].[WorkerDiagnosticSlots] SET [PingFailures] = [PingFailures] + 1 WHERE [Slot] = 64";
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
        }, context.CancellationToken));
        await ReusableServiceDatabase.ExecuteAsync((database, _) =>
        {
            Assert.AreNotEqual(prior, database.DatabaseName);
            return Task.CompletedTask;
        }, context.CancellationToken);
    }

    [TestMethod]
    public async Task SeedChangesAndResetFailure_DiscardDatabase()
    {
        string? prior = null;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            prior = database.DatabaseName;
            await using ServiceObservabilityDbContext db = Open(database.ConnectionString);
            await db.Database.ExecuteSqlRawAsync("UPDATE [service].[ReceptionRejections] SET [ObservedCount] = 1 WHERE [Kind] = 1", token);
        }, context.CancellationToken));
        await ReusableServiceDatabase.ExecuteAsync((database, _) =>
        {
            Assert.AreNotEqual(prior, database.DatabaseName);
            prior = database.DatabaseName;
            return Task.CompletedTask;
        }, context.CancellationToken);
        await Assert.ThrowsExactlyAsync<AggregateException>(() => ReusableServiceDatabase.ExecuteAsync((_, _) => Task.CompletedTask,
            context.CancellationToken, _ => Task.FromException(new InvalidOperationException("reset")),
            _ => ValueTask.FromException(new InvalidOperationException("dispose"))));
        await ReusableServiceDatabase.ExecuteAsync((database, _) =>
        {
            Assert.AreNotEqual(prior, database.DatabaseName);
            return Task.CompletedTask;
        }, context.CancellationToken);
        await AssertEmptyAsync();
    }

    private Task AssertEmptyAsync() => ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
    {
        await using ServiceObservabilityDbContext db = Open(database.ConnectionString);
        Assert.AreEqual(0, await db.Services.CountAsync(token));
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM [service].[ReceptionRejections] WHERE [ObservedCount] = 0";
        Assert.AreEqual(3, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
        command.CommandText = "SELECT COUNT(*) FROM [service].[__EFMigrationsHistory]";
        Assert.IsGreaterThan(0, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
    }, context.CancellationToken);

    private static ServiceObservabilityDbContext Open(string connection) => new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
        .UseSqlServer(connection, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options);
}
