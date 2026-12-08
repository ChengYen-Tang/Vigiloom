extern alias IdentityHost;

using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Identity.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IdentityDataMigrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Copy_PreservesIdentityAndRejectsNonEmptyTarget() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            using WebApplicationFactory<IdentityHost::Program> sourceHost = Host(source.ConnectionString);
            using WebApplicationFactory<IdentityHost::Program> targetHost = Host(target.ConnectionString);
            IDbContextFactory<IdentityAccessDbContext> sourceContexts = sourceHost.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            IDbContextFactory<IdentityAccessDbContext> targetContexts = targetHost.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            await using (IdentityAccessDbContext db = await sourceContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (IdentityAccessDbContext db = await targetContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await RoleInitializer.InitializeAsync(sourceContexts, token);
            Guid userId;
            string stamp;
            string key;
            Guid credentialId;
            await using (AsyncServiceScope scope = sourceHost.Services.CreateAsyncScope())
            {
                UserManager<Account>? users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? user = new() { UserName = "migrated-user" };
                Assert.IsTrue((await users.CreateAsync(user, "Existing-Password-123")).Succeeded);
                Assert.IsTrue((await users.AddToRoleAsync(user, BuiltInRoles.Administrator)).Succeeded);
                Assert.IsTrue((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
                Assert.IsTrue((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
                userId = user.Id;
                stamp = await users.GetSecurityStampAsync(user);
                key = (await users.GetAuthenticatorKeyAsync(user))!;
                Assert.IsFalse(string.IsNullOrEmpty(key));
                IdentityAccessDbContext db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
                ApiCredential credential = new("existing", SHA256.HashData(RandomNumberGenerator.GetBytes(32)), true, DateTimeOffset.UtcNow.AddDays(1), userId);
                credentialId = credential.Id;
                db.ApiCredentials.Add(credential);
                db.AccountAuditEvents.Add(new AccountAuditEvent(userId, userId, "InitialAdministratorCreated", DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(token);
            }
            await using (SqlConnection connection = new(target.ConnectionString))
            {
                await connection.OpenAsync(token);
                await using (SqlCommand reject = new("ALTER TABLE [identity].[ApiCredentials] ADD CONSTRAINT [CK_TestRejectWrite] CHECK ([CanWrite] = 0)", connection))
                    await reject.ExecuteNonQueryAsync(token);
                await Assert.ThrowsAsync<SqlException>(async () => await IdentityDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token));
                await using (SqlCommand count = new("SELECT COUNT(*) FROM [identity].[AspNetUsers]", connection))
                    Assert.AreEqual(0, (int)(await count.ExecuteScalarAsync(token))!);
                await using (SqlCommand remove = new("ALTER TABLE [identity].[ApiCredentials] DROP CONSTRAINT [CK_TestRejectWrite]", connection))
                    await remove.ExecuteNonQueryAsync(token);
            }
            await IdentityDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token);
            await using (AsyncServiceScope scope = targetHost.Services.CreateAsyncScope())
            {
                UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? user = await users.FindByIdAsync(userId.ToString("D"));
                Assert.IsNotNull(user);
                Assert.AreEqual(stamp, await users.GetSecurityStampAsync(user));
                Assert.AreEqual(key, await users.GetAuthenticatorKeyAsync(user));
                Assert.IsTrue(await users.CheckPasswordAsync(user, "Existing-Password-123"));
                Assert.IsTrue(await users.IsInRoleAsync(user, BuiltInRoles.Administrator));
                IdentityAccessDbContext db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
                Assert.IsTrue(await db.ApiCredentials.AnyAsync(item => item.Id == credentialId, token));
                Assert.IsTrue(await db.AccountAuditEvents.AnyAsync(item => item.Action == "InitialAdministratorCreated", token));
            }
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await IdentityDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token));
        }, outerToken), TestContext.CancellationToken);

    private static WebApplicationFactory<IdentityHost::Program> Host(string connection) =>
        new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:VigiloomIdentity"] = connection
            })));
}
