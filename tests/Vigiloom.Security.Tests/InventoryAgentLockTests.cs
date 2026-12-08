using Microsoft.Data.SqlClient;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InventoryAgentLockTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Lock_SerializesOneAgentWithoutBlockingAnother() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await using SqlConnection first = new(database.ConnectionString);
            await using SqlConnection second = new(database.ConnectionString);
            await first.OpenAsync(token);
            await second.OpenAsync(token);
            await using System.Data.Common.DbTransaction firstTransaction = await first.BeginTransactionAsync(token);
            await using System.Data.Common.DbTransaction secondTransaction = await second.BeginTransactionAsync(token);
            Guid agent = Guid.CreateVersion7();
            Assert.IsTrue(await InventoryAgentLock.TryAcquireAsync(first, firstTransaction, agent, 0, token));
            Assert.IsFalse(await InventoryAgentLock.TryAcquireAsync(second, secondTransaction, agent, 0, token));
            Assert.IsTrue(await InventoryAgentLock.TryAcquireAsync(second, secondTransaction, Guid.CreateVersion7(), 0, token));
            await firstTransaction.RollbackAsync(token);
            Assert.IsTrue(await InventoryAgentLock.TryAcquireAsync(second, secondTransaction, agent, 0, token));
            await secondTransaction.RollbackAsync(token);
        }, TestContext.CancellationToken);
}
