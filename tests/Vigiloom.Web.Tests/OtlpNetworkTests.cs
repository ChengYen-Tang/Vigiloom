extern alias ObservabilityHost;

using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;
using ObservabilityHost::Vigiloom.Observability.Persistence;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class OtlpNetworkTests(TestContext context)
{
    [TestMethod]
    public Task OnlyAdministratorsCanChangeTheSharedPolicy() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (users, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(users.ConnectionString, token);
            using WebApplicationFactory<ObservabilityHost::Program> observation = new WebApplicationFactory<ObservabilityHost::Program>().WithWebHostBuilder(host =>
            {
                host.UseSetting("ConnectionStrings:Observability", database.ConnectionString);
                host.UseSetting("Hangfire:Enabled", "false");
                host.UseUrls("http://127.0.0.1:0");
                host.ConfigureTestServices(TelemetryTestHost.RemoveWorkers);
            });
            observation.UseKestrel(0);
            using HttpClient api = observation.CreateClient();
            IDbContextFactory<ServiceObservabilityDbContext> contexts = observation.Services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>();
            await using (ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token))
                await db.Database.MigrateAsync(token);
            string address = observation.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            {
                host.UseSetting("Services:Identity:Url", identity.Address);
                host.UseSetting("Services:Observability:Url", address);
                host.UseSetting("Hangfire:Enabled", "false");
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            const string path = "/settings/otlp-networks";
            async Task<Dictionary<string, string>> Fields()
            {
                AngleSharp.Html.Dom.IHtmlDocument page = await new HtmlParser().ParseDocumentAsync(await admin.GetStringAsync(path, token), token);
                return page.QuerySelectorAll("form.otlp-policy input[type=hidden][name]").ToDictionary(
                    field => field.GetAttribute("name")!, field => field.GetAttribute("value") ?? "");
            }
            async Task<OtlpNetworks> Read() => (await api.GetFromJsonAsync<OtlpNetworks>(OtlpNetworks.Path, token))!;
            Assert.IsTrue((await Read()).AllowAll);
            using HttpResponseMessage denied = await reader.GetAsync(path, token);
            Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            Dictionary<string, string> fields = await Fields();
            fields["mode"] = "custom";
            foreach (string invalid in new[] { "", "10.1", "2001:db8::/129", "10.1.1.20/24" })
            {
                fields["network"] = invalid;
                using HttpResponseMessage invalidResponse = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
                invalidResponse.EnsureSuccessStatusCode();
                Assert.Contains("role=\"alert\"", await invalidResponse.Content.ReadAsStringAsync(token));
                Assert.IsTrue((await Read()).AllowAll);
            }
            fields["network"] = "192.0.2.7";
            using HttpResponseMessage forbidden = await reader.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreNotEqual(HttpStatusCode.OK, forbidden.StatusCode);
            Assert.IsTrue((await Read()).AllowAll);
            using HttpResponseMessage saved = await admin.PostAsync(path, new FormUrlEncodedContent(
                fields.Append(new("network", "2001:db8::/32")).Append(new("network", "192.0.2.7/32"))), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            OtlpNetworks custom = await Read();
            Assert.IsFalse(custom.AllowAll);
            Assert.AreSequenceEqual(new[] { "192.0.2.7/32", "2001:db8::/32" }, custom.Networks);
            AngleSharp.Html.Dom.IHtmlDocument savedPage = await new HtmlParser().ParseDocumentAsync(await admin.GetStringAsync(path, token), token);
            Assert.AreEqual(string.Join('\n', custom.Networks), savedPage.QuerySelector(".otlp-custom")?.GetAttribute("data-initial-entries"));
            Assert.IsTrue(savedPage.QuerySelector("input[value=custom]")!.HasAttribute("checked"));
            fields["mode"] = "all";
            using HttpResponseMessage stale = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.Contains("role=\"alert\"", await stale.Content.ReadAsStringAsync(token));
            Assert.IsFalse((await Read()).AllowAll);
            fields = await Fields();
            fields["mode"] = "all";
            using HttpResponseMessage reset = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, reset.StatusCode);
            Assert.IsTrue((await Read()).AllowAll);
        }, outer), context.CancellationToken);
}
