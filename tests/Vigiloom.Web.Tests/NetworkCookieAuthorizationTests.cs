extern alias NetworkHost;

using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Contracts.Network;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class NetworkCookieAuthorizationTests(TestContext context)
{
    [TestMethod]
    public Task NetworkChecksIdentityRoleAndAntiforgery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            EphemeralDataProtectionProvider protection = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDataProtectionProvider>();
                    services.AddSingleton<IDataProtectionProvider>(protection);
                });
            });
            using WebApplicationFactory<NetworkHost::Program> network = new WebApplicationFactory<NetworkHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("ConnectionStrings:Network", database.ConnectionString);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.UseSetting("Temporal:EnableNetworkWorker", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDataProtectionProvider>();
                    services.AddSingleton<IDataProtectionProvider>(protection);
                    foreach (ServiceDescriptor? service in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                        x.ImplementationType?.Name is "WorkDispatcher" or "PingWorker" or "SpeedWorker" or "NetworkDiagnosticsPublisher").ToArray())
                        services.Remove(service);
                });
            });
            async Task<string> LoginCookieAsync(string name)
            {
                using HttpClient client = PingTestSite.Client(web);
                using HttpResponseMessage page = await client.GetAsync("/account/login", token);
                AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
                AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "login");
                Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
                fields["Input.UserName"] = name;
                fields["Input.Password"] = "Strong-Password-123";
                using HttpResponseMessage response = await client.PostAsync("/account/login", new FormUrlEncodedContent(fields), token);
                Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
                return response.Headers.GetValues("Set-Cookie").Select(x => x.Split(';')[0])
                    .Single(x => x.StartsWith(".AspNetCore.Identity.Application=", StringComparison.Ordinal));
            }
            using HttpClient anonymous = network.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using HttpClient reader = network.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using HttpClient admin = network.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            reader.DefaultRequestHeaders.Add("Cookie", await LoginCookieAsync("reader"));
            admin.DefaultRequestHeaders.Add("Cookie", await LoginCookieAsync("admin"));
            using (HttpResponseMessage denied = await anonymous.GetAsync("/api/v1/settings/speed-tests", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (HttpResponseMessage denied = await reader.GetAsync("/api/v1/settings/speed-tests", token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage denied = await admin.PutAsJsonAsync("/api/v1/settings/speed-tests", new SpeedSettingsInput(false, 6, 2, 40, "version"), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            using (HttpResponseMessage denied = await reader.GetAsync("/api/v1/settings/ping", token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage denied = await admin.PutAsJsonAsync("/api/v1/settings/ping", new PingSettingsInput(30, 2, 3, 1, 64, "version"), token))
                Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        }, context.CancellationToken);
}
