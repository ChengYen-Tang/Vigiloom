extern alias IdentityHost;

using Microsoft.EntityFrameworkCore;
using Vigiloom.Web.Tests.Fixtures;
using IdentityHost::Vigiloom.Identity.Persistence;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[DoNotParallelize]
public sealed class IdentityCasesTests(TestContext context)
{
    [TestMethod]
    public async Task CancelledCase_ReusesOnlyTheSchemaWithFreshAccounts()
    {
        string? database = null;
        Guid[] originalUsers = [];
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        await Assert.ThrowsAsync<OperationCanceledException>(() => IdentityCases.ExecuteAsync(async (identity, token) =>
        {
            await using IdentityAccessDbContext db = await identity.Contexts.CreateDbContextAsync(token);
            database = db.Database.GetDbConnection().Database;
            originalUsers = await db.Users.Select(user => user.Id).ToArrayAsync(token);
            Assert.HasCount(2, originalUsers);
            await identity.SeedAccountAuditAsync(token);
            Assert.AreEqual(2, await db.AccountAuditEvents.CountAsync(token));
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
        }, cancellation.Token));

        await IdentityCases.ExecuteAsync(async (identity, token) =>
        {
            await using IdentityAccessDbContext db = await identity.Contexts.CreateDbContextAsync(token);
            Assert.AreEqual(database, db.Database.GetDbConnection().Database);
            Assert.AreEqual(0, await db.AccountAuditEvents.CountAsync(token));
            Guid[] users = await db.Users.Select(user => user.Id).ToArrayAsync(token);
            Assert.HasCount(2, users);
            Assert.IsEmpty(users.Intersect(originalUsers).ToArray());
        }, context.CancellationToken);
    }
}
