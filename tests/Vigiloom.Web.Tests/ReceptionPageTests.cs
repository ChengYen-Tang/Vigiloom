using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ReceptionPageTests(TestContext context)
{
    [TestMethod]
    public Task ReceptionSummaryIsAdministratorOnly() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<ReceptionManagement>().ConfigurePrimaryHttpMessageHandler(() => new ReceptionHandler()));
            });
            using HttpClient anonymous = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            using HttpClient admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            const string path = "/api/v1/service-reception";
            using (HttpResponseMessage denied = await anonymous.GetAsync(path, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
                Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using HttpResponseMessage response = await admin.GetAsync(path, token);
            response.EnsureSuccessStatusCode();
            SourceReceptionSummary[]? results = await response.Content.ReadFromJsonAsync<SourceReceptionSummary[]>(token);
            Assert.IsNotNull(results);
            Assert.AreEqual("Production source", Assert.ContainsSingle(results).Name);
        }, context.CancellationToken);

    private sealed class ReceptionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object result = request.RequestUri!.AbsolutePath switch
            {
                "/internal/v1/reception" => new[] { new SourceReceptionSummary(Guid.CreateVersion7(), "Production source", null, DateTimeOffset.UtcNow, null, null) },
                _ => throw new InvalidOperationException("Unexpected reception request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
