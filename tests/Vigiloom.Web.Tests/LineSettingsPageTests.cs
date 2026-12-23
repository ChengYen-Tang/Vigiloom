using Vigiloom.Infrastructure.Clients.Platform;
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
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            EditableLine line = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<RemoteLine>().ConfigurePrimaryHttpMessageHandler(() => line));
            });
            web.UseKestrel(0); web.StartServer();
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            IPage page = await browser.NewPageAsync();
            await page.GotoAsync(web.ClientOptions.BaseAddress.ToString().TrimEnd('/') + "/settings/line");
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.GetByLabel("Channel access token").FillAsync("private-access-token");
            await page.GetByLabel("Channel secret").FillAsync("private-channel-secret");
            ILocator aggregation = page.GetByLabel("彙整秒數");
            ILocator channel = page.Locator("form").Filter(new() { Has = aggregation });
            await aggregation.FillAsync("25");
            await page.GetByLabel("啟用 LINE 通知").CheckAsync();
            await channel.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
            await page.GetByText("設定已儲存", new() { Exact = true }).WaitForAsync();
            Assert.AreEqual("25", await aggregation.InputValueAsync());
            Assert.AreEqual("", await page.GetByLabel("Channel access token").InputValueAsync());
            Assert.DoesNotContain("private-access-token", await page.Locator("body").InnerTextAsync());
            ILocator name = page.GetByLabel("群組名稱");
            ILocator group = page.Locator("form").Filter(new() { Has = name });
            await name.FillAsync("維運群組");
            await page.GetByLabel("啟用接收").CheckAsync();
            ILocator saveGroup = group.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true });
            await SaveGroupAsync();
            await Assertions.Expect(name).ToHaveValueAsync("維運群組");
            await name.FillAsync("值班群組");
            await SaveGroupAsync();
            await Assertions.Expect(name).ToHaveValueAsync("值班群組");
            await group.GetByRole(AriaRole.Button, new() { Name = "傳送測試" }).ClickAsync();
            await page.GetByText("測試通知已排入派送。", new() { Exact = true }).WaitForAsync();
            Assert.IsTrue(line.TestQueued);
            ILocator details = page.Locator(".line-recent [data-detail-open]");
            await details.ClickAsync();
            await Assertions.Expect(page.Locator(".line-recent dialog")).ToBeVisibleAsync();
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(details).ToBeFocusedAsync();
            await Assertions.Expect(page.Locator("dialog[data-workspace-dialog]")).ToBeVisibleAsync();

            if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
            {
                await page.SetViewportSizeAsync(390, 844);
                await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "line-settings-mobile.png") });
            }

            Task<IResponse> SaveGroupAsync() => page.RunAndWaitForResponseAsync(
                () => saveGroup.ClickAsync(), response => response.Request.Method == "GET" &&
                    new Uri(response.Url).PathAndQuery == "/settings/line?saved=true");
        }, context.CancellationToken);

    [TestMethod]
    public Task SettingsRequireAdministratorAndDoNotFillSecrets() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services => services.AddHttpClient<RemoteLine>().ConfigurePrimaryHttpMessageHandler(() => new LineHandler()));
            });
            using HttpClient anonymous = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            using HttpClient admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            using (HttpResponseMessage denied = await anonymous.GetAsync("/settings/line", token)) Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
            using (HttpResponseMessage denied = await reader.GetAsync("/settings/line", token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            admin.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
            const string contextQuery = "security=true&deliveryPage=2&line=true";
            const string settingsPath = "/settings/line?fromNotifications=true&" + contextQuery;
            using (HttpResponseMessage delivery = await admin.GetAsync("/notifications?" + contextQuery, token))
            {
                delivery.EnsureSuccessStatusCode();
                AngleSharp.Html.Dom.IHtmlDocument view = await new HtmlParser().ParseDocumentAsync(await delivery.Content.ReadAsStringAsync(token), token);
                Assert.IsNotNull(view.QuerySelector($"a[href='{settingsPath}']"));
                Assert.AreEqual(3, view.QuerySelectorAll(".line-recent li").Length);
            }
            using (HttpResponseMessage english = await admin.GetAsync(settingsPath, token))
            {
                english.EnsureSuccessStatusCode();
                AngleSharp.Html.Dom.IHtmlDocument? document = await new HtmlParser().ParseDocumentAsync(await english.Content.ReadAsStringAsync(token), token);
                Assert.Contains("LINE notifications", document.Body!.TextContent);
                Assert.IsNotNull(document.QuerySelector($"a[href='/notifications?{contextQuery}']"));
                Assert.Contains("Ops", document.Body.TextContent);
                string[] deliveries = document.QuerySelectorAll(".line-recent li").Select(row => row.TextContent).ToArray();
                Assert.HasCount(3, deliveries);
                Assert.Contains("LINE rejected the request", deliveries[2]);
                Assert.Contains("Monitoring alert", deliveries[0]);
                Assert.Contains("Delivery stopped. The retry window expired.", deliveries[0]);
                Assert.Contains("Test notification", deliveries[1]);
                Assert.Contains("Delivery stopped. The channel or recipient group was unavailable.", deliveries[1]);
                AngleSharp.Dom.IElement? tokenField = document.QuerySelector("input[name='Input.AccessToken']");
                AngleSharp.Dom.IElement? secretField = document.QuerySelector("input[name='Input.ChannelSecret']");
                Assert.IsNotNull(tokenField); Assert.IsNotNull(secretField);
                Assert.IsTrue(string.IsNullOrEmpty(tokenField.GetAttribute("value")));
                Assert.IsTrue(string.IsNullOrEmpty(secretField.GetAttribute("value")));
            }
            admin.DefaultRequestHeaders.AcceptLanguage.Clear();
            admin.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-Hans");
            using HttpResponseMessage simplified = await admin.GetAsync("/settings/line", token);
            Assert.Contains("LINE 通知", WebUtility.HtmlDecode(await simplified.Content.ReadAsStringAsync(token)));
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
                    new(Guid.CreateVersion7(), "Ops", "failed", "disabled", DateTimeOffset.UtcNow, true),
                    new(Guid.CreateVersion7(), "Ops", "failed", "rejected", DateTimeOffset.UtcNow, false)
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
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path == "/internal/v1/line/")
            {
                LineChannelChange? change = await request.Content!.ReadFromJsonAsync<LineChannelChange>(cancellationToken: token);
                Assert.IsNotNull(change); Assert.AreNotEqual(Guid.Empty, change.ActorId);
                Assert.AreEqual("private-access-token", change.AccessToken); Assert.AreEqual("private-channel-secret", change.ChannelSecret);
                enabled = change.Enabled; aggregation = change.AggregationSeconds!.Value;
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Put && path == $"/internal/v1/line/groups/{group:D}")
            {
                LineGroupChange? change = await request.Content!.ReadFromJsonAsync<LineGroupChange>(cancellationToken: token);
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
