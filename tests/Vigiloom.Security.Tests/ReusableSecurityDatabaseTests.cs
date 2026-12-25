using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Security.Domain.Integrity;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[DoNotParallelize]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ReusableSecurityDatabaseTests(TestContext context)
{
    [AssemblyCleanup]
    public static async Task Cleanup()
    {
        await ReusableSecurityDatabase.DisposeAsync();
        SqlTestDatabase.CompleteRun();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cases_AreResetAndReuseOwnedDatabaseInEitherOrder(bool reverse)
    {
        string? firstDatabase = null;
        InventorySource[] sources = reverse ? [InventorySource.LinuxRpm, InventorySource.LinuxDpkg] : [InventorySource.LinuxDpkg, InventorySource.LinuxRpm];
        foreach (InventorySource source in sources)
            await ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
            {
                firstDatabase ??= database.DatabaseName;
                Assert.AreEqual(firstDatabase, database.DatabaseName);
                await using SecurityAnalysisDbContext db = Open(database.ConnectionString);
                Assert.AreEqual(0, await db.InventorySources.CountAsync(token));
                db.InventorySources.Add(new InventorySourceState(new InventoryOwner(Guid.CreateVersion7(), Guid.CreateVersion7(), 0), source));
                await db.SaveChangesAsync(token);
            }, context.CancellationToken);
        await ReusableSecurityDatabase.ExecuteAsync(AssertCleanAsync, context.CancellationToken);
    }

    [TestMethod]
    public async Task FailedAndCancelledCases_AreResetBeforeReuse()
    {
        string? firstDatabase = null;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            firstDatabase = database.DatabaseName;
            await WriteAsync(database.ConnectionString, token);
            throw new InvalidOperationException("Expected failure");
        }, context.CancellationToken));
        await ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            Assert.AreEqual(firstDatabase, database.DatabaseName);
            await AssertCleanAsync(database, token);
        }, context.CancellationToken);

        using CancellationTokenSource cancellation = new();
        await Assert.ThrowsAsync<OperationCanceledException>(() => ReusableSecurityDatabase.ExecuteAsync(async (database, token) =>
        {
            await WriteAsync(database.ConnectionString, token);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
        }, cancellation.Token));
        await ReusableSecurityDatabase.ExecuteAsync(AssertCleanAsync, context.CancellationToken);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedCase_ClearsBothSchemasAndPreservesMigrationHistory(bool audit)
    {
        Task ExecuteAsync(Func<SqlTestDatabase, CancellationToken, Task> action) => audit
            ? ReusableSecurityDatabase.ExecuteWithOperationsAsync(action, context.CancellationToken)
            : ReusableSecurityDatabase.ExecuteWithSchedulingAsync(action, context.CancellationToken);

        string? firstDatabase = null;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ExecuteAsync(async (database, token) =>
        {
            firstDatabase = database.DatabaseName;
            await WriteAsync(database.ConnectionString, token);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = audit ? """
                INSERT INTO [operations].[AuditEvents] ([ActorId], [ResourceId], [OccurredAt], [Kind], [Details])
                VALUES (@id, @id, SYSUTCDATETIME(), 1, N'{}')
                """ : """
                INSERT INTO [scheduling].[WorkReceipts] ([MessageId], [PayloadHash], [CompletedAt])
                VALUES (@id, CONVERT(binary(32), 0x01), SYSUTCDATETIME())
                """;
            command.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier).Value = Guid.CreateVersion7();
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
            throw new InvalidOperationException("Expected failure");
        }));

        await ExecuteAsync(async (database, token) =>
        {
            Assert.AreEqual(firstDatabase, database.DatabaseName);
            await AssertCleanAsync(database, token);
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = audit ? "SELECT COUNT(*) FROM [operations].[AuditEvents]" : "SELECT COUNT(*) FROM [scheduling].[WorkReceipts]";
            Assert.AreEqual(0, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
            command.CommandText = audit
                ? "SELECT COUNT(*) FROM [operations].[__EFMigrationsHistory]"
                : "SELECT COUNT(*) FROM [scheduling].[__EFMigrationsHistory]";
            Assert.IsGreaterThan(0, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
        });
    }

    private static async Task WriteAsync(string connectionString, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = Open(connectionString);
        db.InventorySources.Add(new InventorySourceState(new InventoryOwner(Guid.CreateVersion7(), Guid.CreateVersion7(), 0), InventorySource.LinuxDpkg));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        db.IntegrityChanges.Add(new IntegrityChangeRecord
        {
            AgentId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7(), ScopeId = Guid.CreateVersion7(),
            ScopeRevision = 1, Generation = 1, ObservedAt = now, RecordedAt = now,
            Kind = (int)IntegrityChangeType.Added,
            Key = IntegrityKey.Create(IntegrityItemKind.File, ["test"]), AfterJson = "{}", CoverageGap = true
        });
        await db.SaveChangesAsync(token);
    }

    private static async Task AssertCleanAsync(SqlTestDatabase database, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = Open(database.ConnectionString);
        Assert.AreEqual(0, await db.InventorySources.CountAsync(token));
        Assert.AreEqual(0, await db.IntegrityChanges.CountAsync(token));
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync(token);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM [security].[__EFMigrationsHistory]";
        Assert.IsGreaterThan(0, Convert.ToInt32(await command.ExecuteScalarAsync(token)));
    }

    private static SecurityAnalysisDbContext Open(string connection) => new(new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
        .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options);
}
