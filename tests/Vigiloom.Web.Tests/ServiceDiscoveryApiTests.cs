using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Api;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ServiceDiscoveryApiTests(TestContext context)
{
    [TestMethod]
    public Task MutationsRequireAnAdministratorAndAntiforgery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Observability:Url", "http://127.0.0.1:1");
                builder.UseSetting("Hangfire:Enabled", "false");
            });
            using HttpClient anonymous = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            using HttpClient admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);

            await VerifyAsync("sources", new { Name = "Billing" });
            await VerifyAsync("services", new RegisterApplicationInput(Guid.CreateVersion7(), "orders", "production", "Orders", ""));

            async Task VerifyAsync<TRequest>(string route, TRequest input)
            {
                string path = $"/api/v1/service-discovery/{route}";
                using HttpResponseMessage unauthorized = await anonymous.PostAsJsonAsync(path, input, token);
                using HttpResponseMessage forbidden = await reader.PostAsJsonAsync(path, input, token);
                using HttpResponseMessage noAntiforgery = await admin.PostAsJsonAsync(path, input, token);
                Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode, path);
                Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode, path);
                Assert.AreEqual(HttpStatusCode.BadRequest, noAntiforgery.StatusCode, path);
            }
        }, context.CancellationToken);
}
