using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Vigiloom.Contracts.Operations;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Operations;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class LineSettingsPageTests(TestContext context)
{
    [TestMethod]
    [TestCategory("Browser")]
    public Task AdministratorCanConfigureGroupAndQueueTest() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            var line = new EditableLine();
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<RemoteLine>().ConfigurePrimaryHttpMessageHandler(() => line));
            });
            web.UseKestrel(0); web.StartServer();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var page = await browser.NewPageAsync();
            await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + "/settings/line");
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.GetByLabel("Channel access token").FillAsync("private-access-token");
            await page.GetByLabel("Channel secret").FillAsync("private-channel-secret");
            await page.Locator("#line-aggregation").FillAsync("25");
            await page.GetByLabel("啟用 LINE 通知").CheckAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "儲存設定", Exact = true }).ClickAsync();
            await page.GetByText("設定已儲存。", new() { Exact = true }).WaitForAsync();
            Assert.AreEqual("25", await page.Locator("#line-aggregation").InputValueAsync());
            Assert.AreEqual("", await page.GetByLabel("Channel access token").InputValueAsync());
            Assert.DoesNotContain("private-access-token", await page.Locator("body").InnerTextAsync());
            await page.GetByLabel("群組名稱").FillAsync("維運群組");
            await page.GetByRole(AriaRole.Button, new() { Name = "確認啟用" }).ClickAsync();
            await page.GetByLabel("群組名稱").FillAsync("值班群組");
            await page.GetByRole(AriaRole.Button, new() { Name = "儲存名稱" }).ClickAsync();
            await page.GetByText("值班群組", new() { Exact = true }).WaitForAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "發送測試通知" }).ClickAsync();
            await page.GetByText("測試通知已排入，等待背景工作處理。", new() { Exact = true }).WaitForAsync();
            Assert.IsTrue(line.TestQueued);
        }, context.CancellationToken);

    [TestMethod]
    public Task SettingsRequireAdministratorAndDoNotFillSecrets() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<RemoteLine>().ConfigurePrimaryHttpMessageHandler(() => new LineHandler()));
            });
            using var anonymous = PingTestSite.Client(web);
            using var reader = PingTestSite.Client(web);
            using var admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            using (var denied = await anonymous.GetAsync("/settings/line", token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using (var denied = await reader.GetAsync("/settings/line", token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            admin.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            using (var english = await admin.GetAsync("/settings/line", token))
            {
                english.EnsureSuccessStatusCode();
                var document = await new HtmlParser().ParseDocumentAsync(await english.Content.ReadAsStringAsync(token), token);
                Assert.Contains("LINE notification settings", document.Body!.TextContent);
                Assert.Contains("Ops", document.Body.TextContent);
                Assert.Contains("does not mean the message was delivered", document.Body.TextContent);
                string[] deliveries = document.QuerySelectorAll(".line-recent li").Select(row => row.TextContent).ToArray();
                Assert.HasCount(2, deliveries);
                Assert.Contains("Monitoring alert", deliveries[0]);
                Assert.Contains("Delivery stopped. The retry window expired.", deliveries[0]);
                Assert.Contains("Test notification", deliveries[1]);
                Assert.Contains("Delivery stopped. The channel or recipient group was unavailable.", deliveries[1]);
                var tokenField = document.QuerySelector("#line-token");
                var secretField = document.QuerySelector("#line-secret");
                Assert.IsNotNull(tokenField); Assert.IsNotNull(secretField);
                Assert.IsTrue(string.IsNullOrEmpty(tokenField.GetAttribute("value")));
                Assert.IsTrue(string.IsNullOrEmpty(secretField.GetAttribute("value")));
            }
            admin.DefaultRequestHeaders.AcceptLanguage.Clear();
            admin.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-Hans");
            using var simplified = await admin.GetAsync("/settings/line", token);
            Assert.Contains("LINE 通知设置", WebUtility.HtmlDecode(await simplified.Content.ReadAsStringAsync(token)));
        }, context.CancellationToken);

    private sealed class LineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            object response = request.RequestUri!.AbsolutePath switch
            {
                "/internal/v1/line/" => new LineChannelInfo(true, true, true,
                    [new LineGroupInfo(Guid.CreateVersion7(), "Csettings-test", "Ops", true, DateTimeOffset.UtcNow)], 15),
                "/internal/v1/line/deliveries" => new LineDeliveryInfoSummary[]
                {
                    new(Guid.CreateVersion7(), "Ops", "failed", "retry_expired", DateTimeOffset.UtcNow, false),
                    new(Guid.CreateVersion7(), "Ops", "failed", "disabled", DateTimeOffset.UtcNow, true)
                },
                _ => throw new InvalidOperationException("Unexpected LINE request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }
    private sealed class EditableLine : HttpMessageHandler
    {
        private readonly Guid group = Guid.CreateVersion7(), delivery = Guid.CreateVersion7();
        private bool enabled, approved; private string? name; private int aggregation = 15;
        public bool TestQueued { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path == "/internal/v1/line/")
            {
                var change = await request.Content!.ReadFromJsonAsync<LineChannelChange>(cancellationToken: token);
                Assert.IsNotNull(change); Assert.AreNotEqual(Guid.Empty, change.ActorId);
                Assert.AreEqual("private-access-token", change.AccessToken); Assert.AreEqual("private-channel-secret", change.ChannelSecret);
                enabled = change.Enabled; aggregation = change.AggregationSeconds!.Value;
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Put && path == $"/internal/v1/line/groups/{group:D}")
            {
                var change = await request.Content!.ReadFromJsonAsync<LineGroupChange>(cancellationToken: token);
                Assert.IsNotNull(change); Assert.AreNotEqual(Guid.Empty, change.ActorId);
                name = change.Name; approved = change.Approved; return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post && path == $"/internal/v1/line/groups/{group:D}/test")
            { Assert.IsTrue(approved); TestQueued = true; return Json(new LineTestDelivery(delivery)); }
            if (path == "/internal/v1/line/") return Json(new LineChannelInfo(enabled, enabled, enabled,
                [new LineGroupInfo(group, "Ctest-group", name, approved, DateTimeOffset.UtcNow)], aggregation));
            if (path == "/internal/v1/line/deliveries") return Json(TestQueued ? new[] { new LineDeliveryInfoSummary(delivery, name!, "pending", null, DateTimeOffset.UtcNow) } : []);
            if (path == $"/internal/v1/line/deliveries/{delivery:D}") return Json(new LineDeliveryInfo(delivery, "pending", null, DateTimeOffset.UtcNow, null));
            throw new InvalidOperationException("Unexpected LINE request.");
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
