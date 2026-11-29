using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Operations;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AuditSourcePageTests(TestContext context)
{
    [TestMethod]
    public Task AccountsAuditSafelyDisplaysSystemAndUnknownActions() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            await identity.SeedAccountAuditAsync(token);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:HostMonitoring:Url", "http://host"); builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Hangfire:Enabled", "false");
            });
            using var admin = PingTestSite.Client(web); await PingTestSite.LoginAsync(admin, "admin", token);
            using var response = await admin.GetAsync("/settings/audit?source=accounts", token);
            response.EnsureSuccessStatusCode();
            var body = (await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
            Assert.Contains("完成密碼重設", body); Assert.Contains("系統／機器流程", body);
            Assert.Contains("未支援的紀錄", body); Assert.DoesNotContain("unapproved-sensitive-action", body);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorCanReadSelectedAuditSource() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var handler = new AuditHandler();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Services:HostMonitoring:Url", "http://host");
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient<RemoteAuditQuery>().ConfigurePrimaryHttpMessageHandler(() => handler));
            });
            using var anonymous = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            using var admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            var now = DateTimeOffset.UtcNow;
            var api = $"/api/v1/operations/audit/agent-inbox?from={Uri.EscapeDataString(now.AddDays(-1).ToString("O"))}&to={Uri.EscapeDataString(now.AddDays(1).ToString("O"))}";
            using (var response = await anonymous.GetAsync(api, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            using (var response = await reader.GetAsync(api, token)) Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            using (var response = await admin.GetAsync(api, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore);
                var records = await response.Content.ReadFromJsonAsync<OperationAuditPage>(cancellationToken: token);
                Assert.AreEqual(new AgentInboxSettingsChanged(86400, 7, 3600, 2, "old", "new"), records!.Items.Single().AgentInboxSettings);
            }
            using (var response = await anonymous.GetAsync("/settings/audit?source=agent-inbox", token))
                Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
            using (var response = await reader.GetAsync("/settings/audit?source=agent-inbox", token))
                Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
            using (var response = await admin.GetAsync("/settings/audit?source=agent-inbox", token))
            {
                response.EnsureSuccessStatusCode();
                var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(token));
                Assert.Contains("Agent 收據保存", html);
                Assert.Contains("86400 → 3600 秒", html);
                Assert.Contains("7 → 2 天", html);
            }
            Assert.AreEqual("/internal/v1/audit/agent-inbox", handler.LastPath);
            using (var response = await admin.GetAsync("/settings/audit?source=speed", token))
            {
                response.EnsureSuccessStatusCode();
                var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(token));
                Assert.Contains("網路測速設定", html);
                Assert.Contains("已儲存", html);
            }
            Assert.AreEqual("/internal/v1/audit/general", handler.LastPath);
            foreach (var (culture, expected) in new[]
            {
                ("en", new[] { "Type: Devices", "Type: Application service", "Type: Groups" }),
                ("zh-Hant", new[] { "類型：設備", "類型：應用服務", "類型：群組" }),
                ("zh-Hans", new[] { "类型：设备", "类型：应用服务", "类型：群组" })
            })
            {
                admin.DefaultRequestHeaders.AcceptLanguage.Clear();
                admin.DefaultRequestHeaders.AcceptLanguage.ParseAdd(culture);
                using var response = await admin.GetAsync("/settings/audit?source=publications", token);
                response.EnsureSuccessStatusCode();
                var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(token));
                foreach (var label in expected) Assert.Contains(label, html);
            }
            admin.DefaultRequestHeaders.AcceptLanguage.Clear();
            using (var response = await admin.GetAsync("/settings/audit?from=2026-02-02&to=2026-02-01", token))
            {
                var document = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
                Assert.Contains("開始日期不能晚於結束日期", document.Body!.TextContent);
                Assert.AreEqual("audit-date-error", document.QuerySelector("#audit-from")?.GetAttribute("aria-describedby"));
            }
        }, context.CancellationToken);

    private sealed class AuditHandler : HttpMessageHandler
    {
        public string? LastPath { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            LastPath = request.RequestUri!.AbsolutePath;
            var now = DateTimeOffset.UtcNow;
            var actor = Guid.CreateVersion7();
            var resource = Guid.CreateVersion7();
            if (LastPath.EndsWith("publication", StringComparison.Ordinal))
            {
                var entries = new[] { PublicationResourceKind.Device, PublicationResourceKind.Service, PublicationResourceKind.Group }
                    .Select(kind => new OperationAuditEntry(now, actor, resource, null, Publication: new(kind, false, true, false))).ToArray();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new OperationAuditPage(entries, 1, false, false)) });
            }
            OperationAuditEntry entry = LastPath.EndsWith("agent-inbox", StringComparison.Ordinal)
                ? new(now, actor, resource, null, AgentInboxSettings: new(86400, 7, 3600, 2, "old", "new"))
                : new(now, actor, resource, new(new(true, 24, 1, 40), new(false, 6, 2, 40), "old", "new"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new OperationAuditPage([entry], 1, false, false)) });
        }
    }
}
