using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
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
    public Task RejectionSummaryIsAdministratorOnly() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<ReceptionManagement>().ConfigurePrimaryHttpMessageHandler(() => new ReceptionHandler()));
            });
            using var anonymous = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            using var admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            const string path = "/settings/service-reception";
            using (var denied = await anonymous.GetAsync(path, token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using var response = await admin.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync(token);
            var page = await new HtmlParser().ParseDocumentAsync(html, token);
            Assert.Contains("服務未核准或已停收", page.Body!.TextContent);
            Assert.Contains("全部來源：2 次", page.Body.TextContent);
            Assert.Contains("Collector", page.Body.TextContent);
            Assert.Contains("Production source", page.Body.TextContent);
            Assert.IsNotNull(page.QuerySelector("a[href='/settings/collector-reports']"));
        }, context.CancellationToken);

    private sealed class ReceptionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object result = request.RequestUri!.AbsolutePath switch
            {
                "/internal/v1/reception" => new[] { new SourceReceptionSummary(Guid.CreateVersion7(), "Production source", null, DateTimeOffset.UtcNow, null, null) },
                "/internal/v1/reception/rejections" => new[] { new ReceptionRejectionCount(3, 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 2, Guid.CreateVersion7(), "Collector") },
                _ => throw new InvalidOperationException("Unexpected reception request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
