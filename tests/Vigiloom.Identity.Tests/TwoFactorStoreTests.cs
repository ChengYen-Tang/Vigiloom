extern alias IdentityHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Vigiloom.Contracts.Identity;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;
using Vigiloom.Identity.Application;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Identity.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TwoFactorStoreTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task UserCanEnableAndDisableAuthenticatorWithRecoveryCode() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            const string secret = "test-only-bootstrap-secret-with-adequate-length";
            using WebApplicationFactory<IdentityHost::Program> factory = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:VigiloomIdentity"] = database.ConnectionString,
                    ["Vigiloom:SetupToken"] = secret
                }));
            });
            IDbContextFactory<IdentityAccessDbContext> contexts = factory.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await RoleInitializer.InitializeAsync(contexts, token);
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
                Assert.AreEqual(InitialAdministratorStatus.Created, (await scope.ServiceProvider.GetRequiredService<InitialAdministrator>()
                    .CreateAsync(secret, "admin", "Strong-Password-123", token)).Status);
            async Task<System.Security.Claims.ClaimsPrincipal> Principal()
            {
                await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
                UserManager<Account> manager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? account = await manager.FindByNameAsync("admin");
                Assert.IsNotNull(account);
                return await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<Account>>().CreateAsync(account);
            }
            System.Security.Claims.ClaimsPrincipal? principal = await Principal();
            string key;
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                TwoFactorManagement management = scope.ServiceProvider.GetRequiredService<TwoFactorManagement>();
                Assert.AreEqual(TwoFactorStatus.InvalidCredentials, (await management.BeginAsync(principal, "wrong", token)).Status);
                TwoFactorResult started = await management.BeginAsync(principal, "Strong-Password-123", token);
                Assert.AreEqual(TwoFactorStatus.Success, started.Status);
                Assert.IsNotNull(started.Key);
                key = started.Key;
            }
            principal = await Principal();
            string recoveryCode;
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                TwoFactorManagement management = scope.ServiceProvider.GetRequiredService<TwoFactorManagement>();
                Assert.AreEqual(TwoFactorStatus.InvalidCredentials, (await management.EnableAsync(principal, "000000", token)).Status);
                TwoFactorResult enabled = await management.EnableAsync(principal, new Totp(Base32Encoding.ToBytes(key)).ComputeTotp(), token);
                Assert.AreEqual(TwoFactorStatus.Success, enabled.Status);
                Assert.HasCount(10, enabled.RecoveryCodes);
                recoveryCode = enabled.RecoveryCodes[0];
            }
            principal = await Principal();
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                TwoFactorManagement management = scope.ServiceProvider.GetRequiredService<TwoFactorManagement>();
                Assert.AreEqual(TwoFactorStatus.InvalidCredentials, (await management.DisableAsync(principal, "wrong", recoveryCode, token)).Status);
                Assert.AreEqual(TwoFactorStatus.Success, (await management.DisableAsync(principal, "Strong-Password-123", recoveryCode, token)).Status);
            }
            await using AsyncServiceScope checkScope = factory.Services.CreateAsyncScope();
            UserManager<Account> managerCheck = checkScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
            Account? checkedAccount = await managerCheck.FindByNameAsync("admin");
            Assert.IsNotNull(checkedAccount);
            Assert.IsFalse(await managerCheck.GetTwoFactorEnabledAsync(checkedAccount));
            Assert.AreEqual(0, await managerCheck.CountRecoveryCodesAsync(checkedAccount));
            Assert.IsNull(await managerCheck.GetAuthenticatorKeyAsync(checkedAccount));
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task AuthenticatorSecrets_AreEncryptedAndRecoveryCodesAreSingleUseUnderConcurrency() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            const string secret = "test-only-bootstrap-secret-with-adequate-length";
            using WebApplicationFactory<IdentityHost::Program> factory = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:VigiloomIdentity"] = database.ConnectionString,
                    ["Vigiloom:SetupToken"] = secret
                }));
            });
            IDbContextFactory<IdentityAccessDbContext> contexts = factory.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await RoleInitializer.InitializeAsync(contexts, token);
            Guid userId;
            string authenticatorKey;
            string recoveryCode;
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                InitialAdministrator setup = scope.ServiceProvider.GetRequiredService<InitialAdministrator>();
                Assert.AreEqual(InitialAdministratorStatus.Created, (await setup.CreateAsync(secret, "admin", "Strong-Password-123", token)).Status);
                UserManager<Account>? manager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? account = await manager.FindByNameAsync("admin");
                Assert.IsNotNull(account);
                userId = account.Id;
                Assert.IsTrue((await manager.ResetAuthenticatorKeyAsync(account)).Succeeded);
                authenticatorKey = (await manager.GetAuthenticatorKeyAsync(account))!;
                Assert.IsTrue((await manager.SetTwoFactorEnabledAsync(account, true)).Succeeded);
                string[] codes = (await manager.GenerateNewTwoFactorRecoveryCodesAsync(account, 4))!.ToArray();
                Assert.HasCount(4, codes);
                recoveryCode = codes[0];
            }
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                string?[] values = await db.UserTokens.Where(item => item.UserId == userId).Select(item => item.Value).ToArrayAsync(token);
                Assert.HasCount(2, values);
                Assert.DoesNotContain(value => value is not null && (value.Contains(authenticatorKey, StringComparison.Ordinal) || value.Contains(recoveryCode, StringComparison.Ordinal)), values);
            }
            async Task<bool> Redeem()
            {
                await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
                UserManager<Account> manager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? account = await manager.FindByIdAsync(userId.ToString());
                Assert.IsNotNull(account);
                return (await manager.RedeemTwoFactorRecoveryCodeAsync(account, recoveryCode)).Succeeded;
            }
            bool[] results = await Task.WhenAll(Redeem(), Redeem());
            Assert.HasCount(1, results.Where(success => success));
            await using AsyncServiceScope checkScope = factory.Services.CreateAsyncScope();
            UserManager<Account> checkManager = checkScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
            Account? checkedAccount = await checkManager.FindByIdAsync(userId.ToString());
            Assert.IsNotNull(checkedAccount);
            Assert.AreEqual(3, await checkManager.CountRecoveryCodesAsync(checkedAccount));
            Assert.AreEqual(authenticatorKey, await checkManager.GetAuthenticatorKeyAsync(checkedAccount));
        }, TestContext.CancellationToken);
}
