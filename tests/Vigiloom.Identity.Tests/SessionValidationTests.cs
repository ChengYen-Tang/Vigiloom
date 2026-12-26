extern alias IdentityHost;

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
            int accountReads = 0;
            int commands = 0;
            using WebApplicationFactory<IdentityHost::Program> factory = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:VigiloomIdentity"] = database.ConnectionString }));
                builder.ConfigureServices(services => services.ConfigureDbContext<IdentityAccessDbContext>(options =>
                    options.LogTo((eventId, _) => eventId == RelationalEventId.CommandExecuted, data =>
                    {
                        Interlocked.Increment(ref commands);
                        if (data is CommandExecutedEventData command && command.Command.CommandText.Contains("[AspNetUsers]", StringComparison.Ordinal))
                            Interlocked.Increment(ref accountReads);
                    }), ServiceLifetime.Singleton));
            });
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
            accountReads = 0;
            commands = 0;
            using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/identity/sessions/validate", request, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore ?? false);
                ValidatedSessionResponse? session = await response.Content.ReadFromJsonAsync<ValidatedSessionResponse>(cancellationToken: token);
                Assert.AreEqual(account.Id, session!.AccountId);
                Assert.Contains("ReadOnly", session.Roles);
                Assert.AreEqual(1, accountReads);
                Assert.AreEqual(1, commands);
            }
            Role second = new("Second");
            Assert.IsTrue((await roles.CreateAsync(second)).Succeeded);
            Assert.IsTrue((await roles.AddClaimAsync(second, new Claim("region", "west"))).Succeeded);
            Assert.IsTrue((await roles.AddClaimAsync(second, new Claim("region", "east"))).Succeeded);
            Assert.IsTrue((await users.AddToRoleAsync(account, "Second")).Succeeded);
            Assert.IsTrue((await users.AddClaimAsync(account, new Claim("language", "en"))).Succeeded);
            await VerifyClaimsAsync();
            Assert.IsTrue((await users.RemoveFromRoleAsync(account, "Second")).Succeeded);
            await VerifyClaimsAsync();
            Assert.IsTrue((await users.RemoveFromRoleAsync(account, "ReadOnly")).Succeeded);
            await VerifyClaimsAsync();
            Assert.IsTrue((await users.SetLockoutEnabledAsync(account, true)).Succeeded);
            Assert.IsTrue((await users.SetLockoutEndDateAsync(account, DateTimeOffset.UtcNow.AddMinutes(5))).Succeeded);
            using (HttpResponseMessage locked = await client.PostAsJsonAsync("/internal/identity/sessions/validate", request, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, locked.StatusCode);
            accountReads = 0;
            using (HttpResponseMessage cookie = await client.PostAsJsonAsync("/internal/identity/cookies/validate", request, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, cookie.StatusCode);
                Assert.AreEqual(1, accountReads);
            }
            Assert.IsTrue((await users.SetLockoutEndDateAsync(account, null)).Succeeded);
            Assert.IsTrue((await users.UpdateSecurityStampAsync(account)).Succeeded);
            using HttpResponseMessage revoked = await client.PostAsJsonAsync("/internal/identity/sessions/validate", request, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            using HttpResponseMessage revokedCookie = await client.PostAsJsonAsync("/internal/identity/cookies/validate", request, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, revokedCookie.StatusCode);

            async Task VerifyClaimsAsync()
            {
                ClaimsPrincipal expected = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<Account>>()
                    .CreateAsync(account);
                commands = 0;
                using HttpResponseMessage result = await client.PostAsJsonAsync("/internal/identity/cookies/validate", request, token);
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                ValidatedCookieResponse? actual = await result.Content.ReadFromJsonAsync<ValidatedCookieResponse>(token);
                Assert.AreEqual(2, commands);
                Assert.AreEquivalent(expected.Claims.Select(claim =>
                    new IdentityClaim(claim.Type, claim.Value, claim.ValueType, claim.Issuer, claim.OriginalIssuer)), actual!.Claims);
            }
        }, TestContext.CancellationToken);
}
