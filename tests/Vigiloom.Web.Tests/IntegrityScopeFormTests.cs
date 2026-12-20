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
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            Guid device = Guid.CreateVersion7();
            ScopeHandler security = new(device);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Network:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Resources:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:HostMonitoring:Url", "http://127.0.0.1:1");
                builder.UseSetting("Services:Security:Url", "http://security");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => security));
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            string path = $"/devices/{device:D}/integrity-scopes";
            using (HttpResponseMessage denied = await reader.GetAsync(path, token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            string addPath = path + "?add=true";
            using HttpResponseMessage page = await admin.GetAsync(addPath, token);
            page.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "integrity-scope");
            Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            fields["Input.Kind"] = "Directory";
            fields["Input.Root"] = "C:\\monitored";
            fields["Input.Registry"] = "Registry64";
            fields["Input.Exclusions"] = "ignored.txt";
            fields["Input.Interval"] = "3600";
            fields["Input.Interval"] = "3600";
            fields["Input.Enabled"] = "true";
            fields["Input.Interval"] = "not-a-number";
            using (HttpResponseMessage invalid = await admin.PostAsync(addPath, new FormUrlEncodedContent(fields), token))
            {
                Assert.IsFalse(security.Created);
            }
            fields["Input.Interval"] = "3600";
            using HttpResponseMessage saved = await admin.PostAsync(addPath, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.IsTrue(security.Created);
            string editPath = $"{path}/{security.ScopeId:D}";
            using HttpResponseMessage editPage = await admin.GetAsync(editPath, token);
            editPage.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument editDocument = await new HtmlParser().ParseDocumentAsync(await editPage.Content.ReadAsStringAsync(token), token);
            Assert.IsNull(editDocument.QuerySelector("dialog .overlay, dialog ul.list"));
            Assert.AreEqual(path, editDocument.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
            AngleSharp.Dom.IElement editForm = editDocument.QuerySelectorAll("form").Single(x => x.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "integrity-scope");
            Dictionary<string, string>? edit = editForm.QuerySelectorAll("input[type=hidden][name]").ToDictionary(x => x.GetAttribute("name")!, x => x.GetAttribute("value") ?? "");
            foreach ((string key, string value) in fields.Where(item => item.Key.StartsWith("Input.", StringComparison.Ordinal) && item.Key != "Input.Version")) edit[key] = value;
            edit["Input.Root"] = "C:\\updated";
            using HttpResponseMessage updated = await admin.PostAsync(editPath, new FormUrlEncodedContent(edit), token);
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
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            JsonElement policy = body.GetProperty("policy");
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
