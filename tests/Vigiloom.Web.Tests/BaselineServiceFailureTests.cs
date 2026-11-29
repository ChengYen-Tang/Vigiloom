using System.Net;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class BaselineServiceFailureTests(TestContext context)
{
    [TestMethod]
    public Task SecurityFailureShowsErrorAndDoesNotOfferUnsafeForms() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new Unavailable()));
            });
            using var admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            var source = Guid.CreateVersion7();
            var revision = Guid.CreateVersion7();
            var device = Guid.CreateVersion7();
            foreach (var path in new[] { $"/settings/baseline-checks?source={source:D}&revision={revision:D}",
                         $"/devices/{device:D}/baseline-exception?source=example&revision={revision:D}" })
            {
                using var response = await admin.GetAsync(path, token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var html = await response.Content.ReadAsStringAsync(token);
                var document = await new HtmlParser().ParseDocumentAsync(html, token);
                Assert.IsNotNull(document.QuerySelector("[role='alert']"));
                Assert.IsNull(document.QuerySelector("input[name='_handler'][value='custom-baseline']"));
                Assert.IsNull(document.QuerySelector("input[name='_handler'][value='baseline-exception']"));
            }
        }, context.CancellationToken);

    private sealed class Unavailable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
