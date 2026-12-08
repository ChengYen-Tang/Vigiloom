extern alias IdentityHost;

using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Vigiloom.Contracts.Identity;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Security;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;
using IdentityHost::Vigiloom.Identity.Recovery;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Identity.Application;

namespace Vigiloom.Identity.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AccountAdministrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task AccountOperations_RequireAuthorizationAndProtectLastAdministratorInParallel() =>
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
            {
                InitialAdministrator setup = scope.ServiceProvider.GetRequiredService<InitialAdministrator>();
                Assert.AreEqual(InitialAdministratorStatus.Created,
                    (await setup.CreateAsync(secret, "alice", "Strong-Password-123", token)).Status);
            }
            async Task<(Guid Id, ClaimsPrincipal Principal)> Actor(string name)
            {
                await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
                UserManager<Account> manager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? account = await manager.FindByNameAsync(name);
                Assert.IsNotNull(account);
                IUserClaimsPrincipalFactory<Account> claims = scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<Account>>();
                return (account.Id, await claims.CreateAsync(account));
            }
            async Task<ResetCodeResult> Create(ClaimsPrincipal principal, string name, string role)
            {
                await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<AccountAdministration>()
                    .CreateAsync(principal, name, role, token);
            }
            (Guid Id, ClaimsPrincipal Principal) alice = await Actor("alice");
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                AccountAdministration administration = scope.ServiceProvider.GetRequiredService<AccountAdministration>();
                Assert.AreEqual(AccountOperationStatus.SelfDeletion, (await administration.DeleteAsync(alice.Principal, alice.Id, token)).Status);
                Assert.AreEqual(AccountOperationStatus.LastAdministrator,
                    (await administration.SetRoleAsync(alice.Principal, alice.Id, BuiltInRoles.ReadOnly, token)).Status);
                Assert.AreEqual(AccountOperationStatus.LastAdministrator,
                    (await administration.IssuePasswordResetAsync(alice.Principal, alice.Id, token)).Result.Status);
            }
            ResetCodeResult readerCreation = await Create(alice.Principal, "reader", BuiltInRoles.ReadOnly);
            Assert.AreEqual(AccountOperationStatus.Success, readerCreation.Result.Status);
            Assert.IsNotNull(readerCreation.Code);
            async Task<bool> Redeem(string name, string code)
            {
                await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<AccountPasswordReset>()
                    .RedeemAsync(name, code, "Strong-Password-123", token);
            }
            Assert.IsFalse(await Redeem("reader", "invalid"));
            Assert.IsTrue(await Redeem("reader", readerCreation.Code));
            Assert.IsFalse(await Redeem("reader", readerCreation.Code));
            (Guid Id, ClaimsPrincipal Principal) reader = await Actor("reader");
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                AccountAdministration admin = scope.ServiceProvider.GetRequiredService<AccountAdministration>();
                ResetCodeResult reset = await admin.IssuePasswordResetAsync(alice.Principal, reader.Id, token);
                Assert.AreEqual(AccountOperationStatus.Success, reset.Result.Status);
                Assert.IsNotNull(reset.Code);
                Assert.IsFalse(await Redeem("reader", readerCreation.Code));
                Assert.IsTrue(await Redeem("reader", reset.Code));
            }
            ResetCodeResult bobCreation = await Create(alice.Principal, "bob", BuiltInRoles.Administrator);
            Assert.AreEqual(AccountOperationStatus.Success, bobCreation.Result.Status);
            Assert.IsNotNull(bobCreation.Code);
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                AccountAdministration admin = scope.ServiceProvider.GetRequiredService<AccountAdministration>();
                Assert.AreEqual(AccountOperationStatus.LastAdministrator,
                    (await admin.SetRoleAsync(alice.Principal, alice.Id, BuiltInRoles.ReadOnly, token)).Status);
            }
            Assert.IsTrue(await Redeem("bob", bobCreation.Code));
            (Guid Id, ClaimsPrincipal Principal) bobBeforeReset = await Actor("bob");
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                AccountAdministration admin = scope.ServiceProvider.GetRequiredService<AccountAdministration>();
                ResetCodeResult reset = await admin.IssuePasswordResetAsync(alice.Principal, bobBeforeReset.Id, token);
                Assert.AreEqual(AccountOperationStatus.Success, reset.Result.Status);
                Assert.IsNotNull(reset.Code);
                Assert.AreEqual(AccountOperationStatus.LastAdministrator,
                    (await admin.SetRoleAsync(alice.Principal, alice.Id, BuiltInRoles.ReadOnly, token)).Status);
                Assert.IsTrue(await Redeem("bob", reset.Code));
            }
            reader = await Actor("reader");
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                SelfPasswordChange change = scope.ServiceProvider.GetRequiredService<SelfPasswordChange>();
                Assert.AreEqual(AccountOperationStatus.ValidationFailed,
                    (await change.ChangeAsync(reader.Principal, "wrong", "Different-Password-456", token)).Status);
                Assert.AreEqual(AccountOperationStatus.Success,
                    (await change.ChangeAsync(reader.Principal, "Strong-Password-123", "Different-Password-456", token)).Status);
            }
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
                await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await scope.ServiceProvider.GetRequiredService<SelfPasswordChange>()
                    .ChangeAsync(reader.Principal, "Different-Password-456", "Third-Password-789", token));
            reader = await Actor("reader");
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                UserManager<Account> manager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? account = await manager.FindByIdAsync(reader.Id.ToString());
                Assert.IsNotNull(account);
                DateTimeOffset createdAt = account.CreatedAt;
                DateTimeOffset updatedAt = account.UpdatedAt;
                Assert.IsTrue((await manager.SetUserNameAsync(account, "reader-renamed")).Succeeded);
                Assert.AreEqual(createdAt, account.CreatedAt);
                Assert.IsGreaterThan(updatedAt, account.UpdatedAt);
                Assert.IsTrue((await manager.SetUserNameAsync(account, "reader")).Succeeded);
                ClaimsPrincipal currentPrincipal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<Account>>().CreateAsync(account);
                string before = await manager.GetSecurityStampAsync(account);
                Assert.IsTrue((await manager.SetLockoutEndDateAsync(account, DateTimeOffset.UtcNow.AddMinutes(15))).Succeeded);
                Assert.IsTrue(await scope.ServiceProvider.GetRequiredService<AccountSessionRevocation>().RevokeAsync(currentPrincipal, token));
                await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Entry(account).ReloadAsync(token);
                Assert.AreNotEqual(before, await manager.GetSecurityStampAsync(account));
                Assert.IsTrue((await manager.SetLockoutEndDateAsync(account, null)).Succeeded);
            }
            reader = await Actor("reader");
            string readerKey;
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                TwoFactorResult started = await scope.ServiceProvider.GetRequiredService<TwoFactorManagement>()
                    .BeginAsync(reader.Principal, "Different-Password-456", token);
                Assert.AreEqual(TwoFactorStatus.Success, started.Status);
                Assert.IsNotNull(started.Key);
                readerKey = started.Key;
            }
            reader = await Actor("reader");
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
                Assert.AreEqual(TwoFactorStatus.Success, (await scope.ServiceProvider.GetRequiredService<TwoFactorManagement>()
                    .EnableAsync(reader.Principal, new Totp(Base32Encoding.ToBytes(readerKey)).ComputeTotp(), token)).Status);
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                AccountAdministration admin = scope.ServiceProvider.GetRequiredService<AccountAdministration>();
                Assert.AreEqual(AccountOperationStatus.SelfTwoFactorReset,
                    (await admin.ResetTwoFactorAsync(alice.Principal, alice.Id, "Strong-Password-123", token)).Status);
                Assert.AreEqual(AccountOperationStatus.InvalidCredentials,
                    (await admin.ResetTwoFactorAsync(alice.Principal, reader.Id, "wrong", token)).Status);
                Assert.AreEqual(AccountOperationStatus.Success,
                    (await admin.ResetTwoFactorAsync(alice.Principal, reader.Id, "Strong-Password-123", token)).Status);
            }
            reader = await Actor("reader");
            (Guid Id, ClaimsPrincipal Principal) bob = await Actor("bob");
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                AccountAdministration administration = scope.ServiceProvider.GetRequiredService<AccountAdministration>();
                await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await administration.ListAsync(reader.Principal, cancellationToken: token));
                Assert.AreEqual(3, (await administration.ListAsync(alice.Principal, cancellationToken: token)).TotalCount);
            }
            async Task<AccountOperationStatus?> Demote(ClaimsPrincipal principal, Guid target)
            {
                await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
                try
                {
                    return (await scope.ServiceProvider.GetRequiredService<AccountAdministration>()
                        .SetRoleAsync(principal, target, BuiltInRoles.ReadOnly, token)).Status;
                }
                catch (UnauthorizedAccessException) { return null; }
            }
            await using (AsyncServiceScope staleScope = factory.Services.CreateAsyncScope())
            {
                UserManager<Account> staleManager = staleScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Assert.IsNotNull(await staleManager.FindByIdAsync(alice.Id.ToString()));
                await using (AsyncServiceScope revokeScope = factory.Services.CreateAsyncScope())
                {
                    UserManager<Account> revokeManager = revokeScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                    Account? current = await revokeManager.FindByIdAsync(alice.Id.ToString());
                    Assert.IsNotNull(current);
                    Assert.IsTrue((await revokeManager.UpdateSecurityStampAsync(current)).Succeeded);
                }
                await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await staleScope.ServiceProvider
                    .GetRequiredService<AccountAdministration>().SetRoleAsync(alice.Principal, bob.Id, BuiltInRoles.ReadOnly, token));
            }
            alice = await Actor("alice");
            AccountOperationStatus?[] race = await Task.WhenAll(Demote(alice.Principal, bob.Id), Demote(bob.Principal, alice.Id));
            Assert.HasCount(1, race.Where(status => status == AccountOperationStatus.Success));
            Assert.HasCount(1, race.Where(status => status is null or AccountOperationStatus.LastAdministrator));
            await using IdentityAccessDbContext check = await contexts.CreateDbContextAsync(token);
            Guid adminId = (await check.Roles.SingleAsync(role => role.NormalizedName == "ADMINISTRATOR", token)).Id;
            Assert.AreEqual(1, await check.UserRoles.CountAsync(role => role.RoleId == adminId, token));
            Assert.AreEqual(14, await check.AccountAuditEvents.CountAsync(token));
            Guid remainingId = (await check.UserRoles.SingleAsync(role => role.RoleId == adminId, token)).UserId;
            string remainingName;
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                UserManager<Account> manager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? remaining = await manager.FindByIdAsync(remainingId.ToString());
                Assert.IsNotNull(remaining);
                remainingName = remaining.UserName!;
                Assert.IsTrue((await manager.SetTwoFactorEnabledAsync(remaining, true)).Succeeded);
                Assert.IsTrue((await manager.SetLockoutEndDateAsync(remaining, DateTimeOffset.UtcNow.AddHours(1))).Succeeded);
            }
            // Use a separate service provider like the local command, not the Web host's provider.
            ServiceCollection recoveryServices = new();
            recoveryServices.AddLogging();
            recoveryServices.AddVigiloomDataProtection(new ConfigurationBuilder().Build());
            recoveryServices.AddModuleSqlServer<IdentityAccessDbContext>(database.ConnectionString, "identity");
            recoveryServices.AddIdentityCore<Account>().AddRoles<Role>().AddEntityFrameworkStores<IdentityAccessDbContext>().AddDefaultTokenProviders();
            recoveryServices.AddScoped<IUserStore<Account>, ProtectedUserStore>();
            recoveryServices.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = TimeSpan.FromMinutes(15));
            string recoveryCode;
            using (ServiceProvider recoveryProvider = recoveryServices.BuildServiceProvider())
            await using (AsyncServiceScope scope = recoveryProvider.CreateAsyncScope())
            {
                AdministratorRecovery recovery = new(scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>(),
                    scope.ServiceProvider.GetRequiredService<UserManager<Account>>());
                Assert.IsNull(await recovery.IssueCodeAsync("reader", token));
                string? issued = await recovery.IssueCodeAsync(remainingName, token);
                Assert.IsNotNull(issued);
                recoveryCode = issued;
            }
            Assert.IsTrue(await Redeem(remainingName, recoveryCode));
            Assert.IsFalse(await Redeem(remainingName, recoveryCode));
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                UserManager<Account> manager = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? recovered = await manager.FindByIdAsync(remainingId.ToString());
                Assert.IsNotNull(recovered);
                Assert.IsFalse(await manager.IsLockedOutAsync(recovered));
                Assert.IsFalse(await manager.GetTwoFactorEnabledAsync(recovered));
                Assert.IsTrue(await manager.CheckPasswordAsync(recovered, "Strong-Password-123"));
            }
            Assert.AreEqual(16, await check.AccountAuditEvents.CountAsync(token));
        }, TestContext.CancellationToken);
}
