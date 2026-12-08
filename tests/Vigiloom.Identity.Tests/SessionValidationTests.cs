extern alias IdentityHost;

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Identity;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Identity.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SessionValidationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Validate_UsesCurrentAccountRolesAndSecurityStamp() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<IdentityHost::Program> factory = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:VigiloomIdentity"] = database.ConnectionString })));
            await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
            IdentityAccessDbContext db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
            await db.Database.MigrateAsync(token);
            UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
            RoleManager<Role> roles = scope.ServiceProvider.GetRequiredService<RoleManager<Role>>();
            Assert.IsTrue((await roles.CreateAsync(new Role("ReadOnly"))).Succeeded);
            Account account = new() { UserName = "reader" };
            Assert.IsTrue((await users.CreateAsync(account)).Succeeded);
            Assert.IsTrue((await users.AddToRoleAsync(account, "ReadOnly")).Succeeded);
            string stamp = await users.GetSecurityStampAsync(account);
            ValidateSessionRequest request = new(account.Id, stamp);
            using HttpClient client = factory.CreateClient();
            using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/identity/sessions/validate", request, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore ?? false);
                ValidatedSessionResponse? session = await response.Content.ReadFromJsonAsync<ValidatedSessionResponse>(cancellationToken: token);
                Assert.AreEqual(account.Id, session!.AccountId);
                CollectionAssert.Contains(session.Roles, "ReadOnly");
            }
            Assert.IsTrue((await users.UpdateSecurityStampAsync(account)).Succeeded);
            using HttpResponseMessage revoked = await client.PostAsJsonAsync("/internal/identity/sessions/validate", request, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
        }, TestContext.CancellationToken);
}
