extern alias IdentityHost;

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using IdentityHost::Vigiloom.Identity.Domain;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;
using Vigiloom.Web.Authentication;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class WorkspaceIdentityHttpTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Workspace_UsesCurrentIdentityAndRejectsRevokedSession() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Services:Identity:Url"] = identity.Address,
                    ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1"
                }));
            });
            using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
            using (HttpResponseMessage anonymous = await client.GetAsync("/api/v1/workspace/identity", token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (HttpResponseMessage anonymousPage = await client.GetAsync("/workspace", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, anonymousPage.StatusCode);
                Assert.DoesNotContain("reader", await anonymousPage.Content.ReadAsStringAsync(token));
            }
            await PingTestSite.LoginAsync(client, "reader", token);
            using (HttpResponseMessage page = await client.GetAsync("/workspace", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
                Assert.IsTrue(page.Headers.CacheControl?.NoStore);
                string html = await page.Content.ReadAsStringAsync(token);
                Assert.Contains("reader", html);
                Assert.Contains("Read only", html);
                Assert.DoesNotContain("Strong-Password-123", html);
            }
            using (HttpResponseMessage response = await client.GetAsync("/api/v1/workspace/identity", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore);
                using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                Assert.AreEqual("reader", json.RootElement.GetProperty("userName").GetString());
                Assert.AreEqual("Read only", json.RootElement.GetProperty("roles")[0].GetString());
            }
            using (HttpResponseMessage denied = await client.GetAsync("/api/v1/accounts", token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            await using (AsyncServiceScope scope = identity.Services.CreateAsyncScope())
            {
                UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? reader = await users.FindByNameAsync("reader");
                Assert.IsNotNull(reader);
                Assert.IsTrue((await users.RemoveFromRoleAsync(reader, BuiltInRoles.ReadOnly)).Succeeded);
                Assert.IsTrue((await users.AddToRoleAsync(reader, BuiltInRoles.Administrator)).Succeeded);
                Assert.IsTrue((await users.UpdateSecurityStampAsync(reader)).Succeeded);
            }
            using (HttpResponseMessage stale = await client.GetAsync("/api/v1/workspace/identity", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, stale.StatusCode);
            using (HttpResponseMessage stalePage = await client.GetAsync("/workspace", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, stalePage.StatusCode);
                Assert.DoesNotContain("reader", await stalePage.Content.ReadAsStringAsync(token));
            }
            await PingTestSite.LoginAsync(client, "reader", token);
            using HttpResponseMessage refreshed = await client.GetAsync("/api/v1/workspace/identity", token);
            using JsonDocument refreshedJson = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync(token));
            Assert.AreEqual("Administrator", refreshedJson.RootElement.GetProperty("roles")[0].GetString());
        }, TestContext.CancellationToken);
}
