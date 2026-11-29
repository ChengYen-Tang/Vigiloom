using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class IntegrityScopeFormTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorCanCreateScopeAndReaderCannotManageIt() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var device = Guid.CreateVersion7();
            var security = new ScopeHandler(device);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => security));
            });
            using var admin = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            var path = $"/devices/{device:D}/integrity-scopes";
            using (var denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using var page = await admin.GetAsync(path, token);
            page.EnsureSuccessStatusCode();
            var document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            var form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "integrity-save");
            var fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Input.Kind"] = "Directory";
            fields["Input.Root"] = "C:\\monitored";
            fields["Input.RegistryView"] = "Registry64";
            fields["Input.Exclusions"] = "ignored.txt";
            fields["Input.ScanIntervalSeconds"] = "3600";
            fields["Input.MaximumEntries"] = "100";
            fields["Input.MaximumFileBytes"] = "1024";
            fields["Input.MaximumScanBytes"] = "10240";
            fields["Input.MaximumDepth"] = "4";
            fields["Input.Enabled"] = "true";
            fields["Input.MaximumEntries"] = "not-a-number";
            using (var invalid = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token))
            {
                var invalidDocument = await new HtmlParser().ParseDocumentAsync(await invalid.Content.ReadAsStringAsync(token), token);
                Assert.Contains("請確認數字及選擇欄位", invalidDocument.QuerySelector("[role=alert]")?.TextContent ?? "");
                Assert.IsFalse(security.Created);
            }
            fields["Input.MaximumEntries"] = "100";
            using var saved = await admin.PostAsync(path, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.IsTrue(security.Created);
            var editPath = $"{path}/{security.ScopeId:D}";
            using var editPage = await admin.GetAsync(editPath, token);
            editPage.EnsureSuccessStatusCode();
            var editDocument = await new HtmlParser().ParseDocumentAsync(await editPage.Content.ReadAsStringAsync(token), token);
            var editForm = editDocument.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "integrity-save");
            var edit = editForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            foreach (var (key, value) in fields.Where(item => item.Key.StartsWith("Input.", StringComparison.Ordinal) && item.Key != "Input.Version")) edit[key] = value;
            edit["Input.Root"] = "C:\\updated";
            using var updated = await admin.PostAsync(editPath, new FormUrlEncodedContent(edit), token);
            Assert.AreEqual(HttpStatusCode.Redirect, updated.StatusCode);
            Assert.IsTrue(security.Updated);
        }, context.CancellationToken);

    private sealed class ScopeHandler(Guid device) : HttpMessageHandler
    {
        public bool Created { get; private set; }
        public bool Updated { get; private set; }
        public Guid ScopeId { get; } = Guid.CreateVersion7();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual($"/internal/v1/devices/{device:D}/integrity-scopes/", request.RequestUri!.AbsolutePath);
                IntegrityScopeView[] items = Created ? [new(new(ScopeId, 1, IntegrityScopeKind.Directory, "C:\\monitored", true,
                    ["ignored.txt"], 3600, 100, 1024, 10240, 4), "version")] : [];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(items) };
            }
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            var policy = body.GetProperty("policy");
            Assert.AreEqual("ignored.txt", policy.GetProperty("exclusions")[0].GetString());
            if (request.Method == HttpMethod.Put)
            {
                Assert.AreEqual($"/internal/v1/devices/{device:D}/integrity-scopes/{ScopeId:D}", request.RequestUri!.AbsolutePath);
                Assert.AreEqual("version", body.GetProperty("version").GetString());
                Assert.AreEqual("C:\\updated", policy.GetProperty("root").GetString());
                Updated = true;
            }
            else
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual($"/internal/v1/devices/{device:D}/integrity-scopes/", request.RequestUri!.AbsolutePath);
                Assert.AreEqual("C:\\monitored", policy.GetProperty("root").GetString());
                Created = true;
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new IntegrityConfigurationResult(IntegrityConfigurationStatus.Success)) };
        }
    }
}
