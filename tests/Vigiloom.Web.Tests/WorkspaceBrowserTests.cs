extern alias IdentityHost;

using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Vigiloom.Contracts.Network;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class WorkspaceBrowserTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task SettingsChange_UpdatesIdleSessionButPreservesDraft() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using BrowserFactory factory = new(database.ConnectionString, "test-only-bootstrap-secret", identityAddress: identity.Address, liveSettings: true);
            factory.UseKestrel(0);
            factory.StartServer();
            string origin = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            const string interval = "input[name='Input.IntervalSeconds']";
            const string version = "input[name='Input.Version']";
            async Task<IPage> OpenAsync()
            {
                IPage page = await browser.NewPageAsync();
                await page.GotoAsync(origin + "/account/login?ReturnUrl=%2Fsettings%2Fping");
                await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
                await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
                await page.RunAndWaitForResponseAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync(),
                    response => response.Url.EndsWith("/workspace/changes", StringComparison.Ordinal) && response.Ok, new() { Timeout = 12000 });
                await Assertions.Expect(page.Locator(interval)).ToHaveValueAsync("30");
                return page;
            }
            IPage idle = await OpenAsync();
            IPage draft = await OpenAsync();
            IPage writer = await OpenAsync();
            await draft.Locator(interval).FillAsync("45");
            await writer.Locator(interval).FillAsync("60");
            await writer.Locator("form:has(input[name='Input.IntervalSeconds']) button[type=submit]").ClickAsync();
            await Assertions.Expect(idle.Locator(interval)).ToHaveValueAsync("60", new() { Timeout = 10000 });
            await Assertions.Expect(idle.Locator(version)).ToHaveValueAsync("v2");
            await Assertions.Expect(idle).ToHaveURLAsync(origin + "/settings/ping");
            await Assertions.Expect(draft.Locator("dialog[open] .live-notice")).ToBeVisibleAsync();
            await Assertions.Expect(draft.Locator(interval)).ToHaveValueAsync("45");
            await Assertions.Expect(draft.Locator(version)).ToHaveValueAsync("v1");
            await draft.Locator("dialog[open] .live-notice a").ClickAsync();
            await Assertions.Expect(draft.Locator(interval)).ToHaveValueAsync("60");
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task AccountActions_OpenOverTheCurrentWorkspaceAndPreserveFilters() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using BrowserFactory factory = new(database.ConnectionString, "test-only-bootstrap-secret", identityAddress: identity.Address);
            factory.UseKestrel(0);
            factory.StartServer();
            string baseAddress = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            IPage page = await browser.NewPageAsync();
            await page.GotoAsync(baseAddress + "/?hours=1");
            await page.GetByRole(AriaRole.Link, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(baseAddress + "/?hours=1");
            await OpenAccountMenuAsync(page);
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "修改密碼", Exact = true })).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "個人存取權杖" }).ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "建立 PAT" }).ClickAsync();
            ILocator patDialog = page.Locator("dialog[open]");
            await patDialog.Locator("input[name='Input.Name']").FillAsync("local test");
            await patDialog.GetByLabel("API", new() { Exact = true }).CheckAsync();
            await patDialog.GetByLabel("MCP", new() { Exact = true }).CheckAsync();
            await patDialog.Locator("select[name='Input.CanWrite']").SelectOptionAsync("true");
            if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } patFolder)
                await page.ScreenshotAsync(new() { Path = Path.Combine(patFolder, "pat-create.png") });
            await patDialog.Locator("input[type=password]").FillAsync("Strong-Password-123");
            await patDialog.GetByRole(AriaRole.Button, new() { Name = "建立 PAT" }).ClickAsync();
            await Assertions.Expect(patDialog.Locator("textarea[readonly]")).ToBeVisibleAsync();
            await patDialog.GetByRole(AriaRole.Link, new() { Name = "完成" }).ClickAsync();
            await Assertions.Expect(patDialog.Locator("tbody")).ToContainTextAsync("API + MCP · 管理員");
            await patDialog.Locator("[data-dialog-close]").First.ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(baseAddress + "/?hours=1");
            await OpenAccountMenuAsync(page);
            const string startScript = "**/start*.js";
            TaskCompletionSource startRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await page.RouteAsync(startScript, async route =>
            {
                startRequested.TrySetResult();
                await releaseStart.Task;
                await route.ContinueAsync();
            });
            Task openDialog = page.GetByRole(AriaRole.Link, new() { Name = "登入與安全", Exact = true }).ClickAsync();
            try
            {
                await startRequested.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                ILocator closedDialog = page.Locator("[data-workspace-dialog]:not([open])");
                await Assertions.Expect(closedDialog).ToBeAttachedAsync();
                await Assertions.Expect(closedDialog).ToBeHiddenAsync();
            }
            finally
            {
                releaseStart.TrySetResult();
                await openDialog;
                await page.UnrouteAsync(startScript);
            }

            ILocator dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "登入與安全", Exact = true });
            await Assertions.Expect(page.Locator("[data-workspace-dialog]:modal")).ToBeVisibleAsync();
            await Assertions.Expect(dialog).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("[inert] main h1")).ToHaveTextAsync("監控總覽");
            await dialog.Locator("[data-dialog-close]").PressAsync("Escape");
            await Assertions.Expect(page).ToHaveURLAsync(baseAddress + "/?hours=1", new() { Timeout = 20000 });
            await Assertions.Expect(page.Locator("[data-workspace-dialog]")).ToHaveCountAsync(0);

            await page.Locator(".rail a[href='/settings']").ClickAsync();
            await Assertions.Expect(page.Locator(".settings-sections")).ToContainTextAsync("使用者與角色");
            await Assertions.Expect(page.Locator(".settings-sections a[href*='/account/change-password']")).ToHaveCountAsync(0);
            await page.SetViewportSizeAsync(390, 844);
            await page.GetByRole(AriaRole.Searchbox, new() { Name = "設定名稱" }).FillAsync("角色");
            await page.GetByRole(AriaRole.Button, new() { Name = "搜尋", Exact = true }).ClickAsync();
            ILocator matches = page.Locator(".settings-sections a");
            await Assertions.Expect(matches).ToHaveCountAsync(1);
            await matches.ClickAsync();
            ILocator users = page.GetByRole(AriaRole.Dialog, new() { Name = "使用者與角色" });
            await Assertions.Expect(users).ToBeVisibleAsync();
            await Assertions.Expect(users.Locator(".user-table")).ToContainTextAsync("admin");
            Assert.IsTrue(await users.Locator(".workspace-dialog-body").EvaluateAsync<bool>("body => body.scrollWidth <= body.clientWidth"));
            if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
                await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "users-mobile.png") });
            await users.GetByRole(AriaRole.Link, new() { Name = "新增帳號" }).ClickAsync();
            await Assertions.Expect(users.Locator("#account-editor")).ToBeVisibleAsync();
            await Assertions.Expect(users.Locator(".user-table, .overlay")).ToHaveCountAsync(0);
            await Assertions.Expect(users.GetByRole(AriaRole.Link, new() { Name = "關閉", Exact = true })).ToHaveCountAsync(1);
            Assert.IsTrue(await users.Locator(".workspace-dialog-body").EvaluateAsync<bool>("body => body.scrollWidth <= body.clientWidth"));
            if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } folder)
                await page.ScreenshotAsync(new() { Path = Path.Combine(folder, "account-editor-mobile.png") });
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(users.Locator(".user-table")).ToBeVisibleAsync();
            await users.Locator(".workspace-dialog-close").ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Searchbox)).ToHaveValueAsync("角色");
            await Assertions.Expect(matches).ToBeFocusedAsync();
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task AutoWorkspace_UsesServerThenCachedWebAssembly_AndRechecksAuthorization() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            const string setupSecret = "test-only-bootstrap-secret-with-adequate-length";
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token, seedAccounts: false);
            using BrowserFactory factory = new(database.ConnectionString, setupSecret, identityAddress: identity.Address);
            factory.UseKestrel(0);
            factory.StartServer();
            await using (AsyncServiceScope scope = identity.Services.CreateAsyncScope())
            {
                Assert.AreEqual(InitialAdministratorStatus.Created, (await scope.ServiceProvider.GetRequiredService<InitialAdministrator>()
                    .CreateAsync(setupSecret, "admin", "Strong-Password-123", token)).Status);
                UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account reader = new() { UserName = "browser-reader" };
                Assert.IsTrue((await users.CreateAsync(reader, "Reader-Password-123")).Succeeded);
                Assert.IsTrue((await users.AddToRoleAsync(reader, BuiltInRoles.ReadOnly)).Succeeded);
            }
            string baseAddress = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
            await using IBrowserContext context = await browser.NewContextAsync();
            IPage? page = await context.NewPageAsync();
            await using AutoRenderGate wasmGate = await AutoRenderGate.HoldAsync(page);
            TaskCompletionSource<IWebSocketRoute> circuit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await page.RouteWebSocketAsync("**/_blazor*", socket =>
            {
                socket.ConnectToServer();
                circuit.TrySetResult(socket);
            });
            System.Collections.Concurrent.ConcurrentQueue<string> diagnostics = new();
            page.Console += (_, message) => diagnostics.Enqueue($"console {message.Type}: {message.Text}");
            page.PageError += (_, message) => diagnostics.Enqueue($"page error: {message}");
            page.Response += (_, response) => { if (response.Status >= 400 && response.Url.Contains("/_framework/", StringComparison.Ordinal)) diagnostics.Enqueue($"framework response: {response.Status} {new Uri(response.Url).AbsolutePath}"); };
            page.RequestFailed += (_, request) => { if (request.Url.Contains("/_framework/", StringComparison.Ordinal)) diagnostics.Enqueue($"framework request: {request.Failure} {new Uri(request.Url).AbsolutePath}"); };
            await page.GotoAsync(baseAddress + "/workspace");
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "監控總覽" })).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("browser-reader");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Reader-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(baseAddress + "/workspace");
            await Assertions.Expect(page.Locator("header").GetByRole(AriaRole.Button, new() { Name = "登出", Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("header .language-choice")).ToBeVisibleAsync();
            try { await Assertions.Expect(page.Locator(".console-session")).ToHaveAttributeAsync("data-runtime", "Server", new() { Timeout = 15000 }); }
            catch (PlaywrightException)
            {
                TestContext.WriteLine(string.Join(Environment.NewLine, diagnostics));
                throw;
            }
            await wasmGate.ReleaseAsync();
            Assert.AreEqual("browser-reader", await page.Locator("#workspace-user").TextContentAsync());
            await OpenAccountMenuAsync(page);
            Assert.Contains("Read only", await page.Locator("[data-account-role]").InnerTextAsync());
            await Assertions.Expect(page.Locator("#components-reconnect-modal")).ToBeHiddenAsync();
            await page.WaitForFunctionAsync("() => performance.getEntriesByType('resource').some(x => x.name.includes('/_framework/Vigiloom.Web.Client.') && x.name.includes('.wasm') && x.responseEnd > 0)",
                null, new() { Timeout = 90000 });
            await context.SetOfflineAsync(true);
            await (await circuit.Task.WaitAsync(TimeSpan.FromSeconds(30), token)).CloseAsync(new() { Code = 1001, Reason = "Simulated network interruption" });
            await page.Locator("#components-reconnect-modal[open]").WaitForAsync(new() { Timeout = 30000 });
            Assert.Contains("連線", await page.Locator("#components-reconnect-modal").InnerTextAsync());
            await context.SetOfflineAsync(false);
            await Assertions.Expect(page.Locator("#components-reconnect-modal")).ToBeHiddenAsync(new() { Timeout = 60000 });
            await OpenAccountMenuAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "重新確認登入狀態" }).ClickAsync();
            await page.Locator("#workspace-user").WaitForAsync(new() { State = WaitForSelectorState.Attached });
            await using (AsyncServiceScope scope = identity.Services.CreateAsyncScope())
            {
                UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? reader = await users.FindByNameAsync("browser-reader");
                Assert.IsNotNull(reader);
                Assert.IsTrue((await users.RemoveFromRoleAsync(reader, BuiltInRoles.ReadOnly)).Succeeded);
                Assert.IsTrue((await users.AddToRoleAsync(reader, BuiltInRoles.Administrator)).Succeeded);
                Assert.IsTrue((await users.UpdateSecurityStampAsync(reader)).Succeeded);
            }
            await ConfirmExpiredAsync(page);
            Assert.AreEqual(0, await page.Locator("#workspace-user").CountAsync());
            await page.GetByRole(AriaRole.Link, new() { Name = "前往登入" }).ClickAsync();
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("browser-reader");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Reader-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.Locator(".console-session[data-runtime='Server'], .console-session[data-runtime='WebAssembly']").WaitForAsync(new() { Timeout = 60000 });
            await page.Locator("#workspace-user").WaitForAsync(new() { Timeout = 60000, State = WaitForSelectorState.Attached });
            await OpenAccountMenuAsync(page);
            Assert.Contains("Administrator", await page.Locator("[data-account-role]").InnerTextAsync());
            string initialResources = await page.EvaluateAsync<string>("""
                async () => JSON.stringify({ caches: await caches.keys(), resources: performance.getEntriesByType('resource')
                    .filter(entry => entry.name.includes('/_framework/')).map(entry => new URL(entry.name).pathname).slice(-12) })
                """);

            // Keep the same browser context so Auto can reuse its downloaded WebAssembly assets.
            bool reachedWebAssembly = await page.Locator(".console-session[data-runtime='WebAssembly']").CountAsync() > 0;
            for (int attempt = 0; attempt < 2 && !reachedWebAssembly; attempt++)
            {
                await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
                await page.ReloadAsync();
                try
                {
                    await page.Locator(".console-session[data-runtime='WebAssembly']").WaitForAsync(new() { Timeout = 5000 });
                    reachedWebAssembly = true;
                }
                catch (TimeoutException) { }
            }
            string finalResources = await page.EvaluateAsync<string>("""
                async () => JSON.stringify({ caches: await caches.keys(), resources: performance.getEntriesByType('resource')
                    .filter(entry => entry.name.includes('/_framework/')).map(entry => new URL(entry.name).pathname).slice(-12) })
                """);
            Assert.IsTrue(reachedWebAssembly, $"Auto did not switch to WebAssembly on a subsequent visit. Initial {initialResources}; final {finalResources}; diagnostics {string.Join(" | ", diagnostics.TakeLast(15))}");
            Assert.AreEqual("browser-reader", await page.Locator("#workspace-user").TextContentAsync());
            await context.SetOfflineAsync(true);
            await OpenAccountMenuAsync(page);
            await page.GetByRole(AriaRole.Button, new() { Name = "重新確認登入狀態" }).ClickAsync();
            await page.GetByRole(AriaRole.Heading, new() { Name = "暫時無法確認登入狀態" }).WaitForAsync();
            Assert.AreEqual(0, await page.Locator("#workspace-user").CountAsync());
            await context.SetOfflineAsync(false);
            await page.GetByRole(AriaRole.Button, new() { Name = "重新嘗試" }).ClickAsync();
            await page.Locator("#workspace-user").WaitForAsync(new() { State = WaitForSelectorState.Attached });
            await using (AsyncServiceScope scope = identity.Services.CreateAsyncScope())
            {
                UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
                Account? reader = await users.FindByNameAsync("browser-reader");
                Assert.IsNotNull(reader);
                Assert.IsTrue((await users.UpdateSecurityStampAsync(reader)).Succeeded);
            }
            await ConfirmExpiredAsync(page);
            Assert.AreEqual(0, await page.Locator("#workspace-user").CountAsync());
        }, TestContext.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ServerCircuit_ChecksTheBrowserTicketWhenTheOriginalLifetimeEnds(bool renew) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            const string setupSecret = "test-only-bootstrap-secret-with-adequate-length";
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token, seedAccounts: false);
            TimeSpan cookieLifetime = TimeSpan.FromSeconds(15);
            using BrowserFactory factory = new(database.ConnectionString, setupSecret, cookieLifetime, identity.Address, renew);
            factory.UseKestrel(0);
            factory.StartServer();
            CookieAuthenticationOptions cookie = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            Assert.AreEqual(cookieLifetime, cookie.ExpireTimeSpan);
            Assert.AreEqual(renew, cookie.SlidingExpiration);
            await using (AsyncServiceScope scope = identity.Services.CreateAsyncScope())
                Assert.AreEqual(InitialAdministratorStatus.Created, (await scope.ServiceProvider.GetRequiredService<InitialAdministrator>()
                    .CreateAsync(setupSecret, "admin", "Strong-Password-123", token)).Status);
            string baseAddress = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
            await using IBrowserContext context = await browser.NewContextAsync();
            IPage page = await context.NewPageAsync();
            await using AutoRenderGate wasmGate = await AutoRenderGate.HoldAsync(page);
            // Simulate a dormant circuit. Leave SignalR's automatic refresh pending until the page
            // closes so only the other tab can renew the cookie before the manual session check.
            await page.RouteAsync("**/_blazor/refresh", _ => Task.CompletedTask);
            await page.GotoAsync(baseAddress + "/workspace");
            await page.GetByRole(AriaRole.Link, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator(".console-session")).ToHaveAttributeAsync("data-runtime", "Server", new() { Timeout = 15000 });
            async Task<DateTimeOffset> BrowserTicketExpiryAsync()
            {
                string value = (await context.CookiesAsync()).Single(item => item.Name == cookie.Cookie.Name).Value;
                return cookie.TicketDataFormat.Unprotect(value)?.Properties.ExpiresUtc
                    ?? throw new AssertFailedException("The browser has no readable application ticket with an expiry.");
            }

            DateTimeOffset originalExpiry = await BrowserTicketExpiryAsync();
            // Keep the original account component open so live updates don't replace it during the wait.
            await OpenAccountMenuAsync(page);
            await wasmGate.ReleaseAsync();
            Assert.AreEqual("admin", await page.Locator("#workspace-user").TextContentAsync());
            if (renew)
            {
                // Another tab makes an authenticated HTTP request while the original circuit stays open.
                TimeSpan untilRenewal = originalExpiry - cookieLifetime / 2 + TimeSpan.FromSeconds(1) - DateTimeOffset.UtcNow;
                if (untilRenewal > TimeSpan.Zero) await Task.Delay(untilRenewal, token);
                await using IAPIResponse response = await context.APIRequest.GetAsync(baseAddress + "/api/v1/workspace/identity");
                Assert.AreEqual(200, response.Status);
                Assert.IsGreaterThan(originalExpiry, await BrowserTicketExpiryAsync());
            }
            TimeSpan remaining = originalExpiry - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
            if (renew)
            {
                await Assertions.Expect(page.Locator(".console-session")).ToHaveAttributeAsync("data-runtime", "Server");
                IResponse check = await page.RunAndWaitForResponseAsync(
                    () => page.GetByRole(AriaRole.Button, new() { Name = "重新確認登入狀態" }).ClickAsync(),
                    baseAddress + "/api/v1/workspace/session");
                Assert.AreEqual(200, check.Status);
                await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "重新確認登入狀態" })).ToBeEnabledAsync();
                Assert.AreEqual("admin", await page.Locator("#workspace-user").TextContentAsync());
                return;
            }
            await ConfirmExpiredAsync(page);
            Assert.AreEqual(0, await page.Locator("#workspace-user").CountAsync());
        }, TestContext.CancellationToken);

    [TestMethod]
    public async Task TimeSeriesChart_RendersRealTimeAxisInServerAndWebAssembly()
    {
        using BrowserFactory factory = new("Server=unused;Database=unused", "unused");
        factory.UseKestrel(0);
        factory.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using IBrowserContext context = await browser.NewContextAsync(new() { TimezoneId = "America/New_York" });
        IPage? page = await context.NewPageAsync();
        await using AutoRenderGate wasmGate = await AutoRenderGate.HoldAsync(page);
        page.PageError += (_, error) => TestContext.WriteLine(error);
        page.Console += (_, message) => TestContext.WriteLine($"{message.Type}: {message.Text}");
        string origin = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        await page.GotoAsync(origin + "/speed-tests");
        await Assertions.Expect(page.Locator("script[data-zone]")).ToHaveAttributeAsync("data-zone", "America/New_York");
        IResponse? response = await page.GotoAsync(origin + "/__test/chart");
        Assert.IsTrue(response?.Ok, $"Chart harness HTTP status: {response?.Status}.");
        await AssertChartAsync(page, "Server");
        Assert.IsNull(await page.EvaluateAsync<string?>("() => localStorage.getItem('blazor-resource-hash:Vigiloom.Web.Client')"));
        await wasmGate.ReleaseAsync();
        await page.WaitForFunctionAsync("() => performance.getEntriesByType('resource').some(x => x.name.includes('/_framework/Vigiloom.Web.Client.') && x.name.includes('.wasm') && x.responseEnd > 0)", null, new() { Timeout = 90000 });
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        await AssertChartAsync(page, "WebAssembly");
    }

    private static async Task OpenAccountMenuAsync(IPage page)
    {
        ILocator menu = page.Locator(".console-session:is([data-runtime='Server'], [data-runtime='WebAssembly']) details");
        if (await menu.GetAttributeAsync("open") is null)
            await menu.Locator("summary").ClickAsync();
    }

    private static async Task ConfirmExpiredAsync(IPage page)
    {
        ILocator? expired = page.GetByRole(AriaRole.Heading, new() { Name = "登入已過期或權限已變更" });
        if (!await expired.IsVisibleAsync())
        {
            try
            {
                await OpenAccountMenuAsync(page);
                await page.GetByRole(AriaRole.Button, new() { Name = "重新確認登入狀態" }).ClickAsync(new() { Timeout = 10000 });
            }
            catch (TimeoutException) { if (!await expired.IsVisibleAsync()) throw; }
        }
        await expired.WaitForAsync();
    }

    private static async Task AssertChartAsync(IPage page, string runtime)
    {
        await page.Locator($"figure[data-runtime='{runtime}']").WaitForAsync(new() { Timeout = 60000 });
        await page.WaitForFunctionAsync("() => { const el = document.querySelector('.time-series-chart [role=img] > div'); return el && window.echarts?.getInstanceByDom(el); }", null, new() { Timeout = 60000 });
        System.Text.Json.JsonElement result = await page.EvaluateAsync<System.Text.Json.JsonElement>("""
            () => {
                const plot = document.querySelector('.time-series-chart [role=img] > div');
                const chart = window.echarts.getInstanceByDom(plot);
                const options = chart.getOption();
                return { useUTC: options.useUTC, axis: options.xAxis[0].type, data: options.series[0].data, connect: options.series[0].connectNulls,
                    renderedWidth: chart.getWidth(), availableWidth: plot.clientWidth };
            }
            """);
        Assert.IsFalse(result.GetProperty("useUTC").GetBoolean());
        // Both samples border the gap, so neither has a line segment to draw.
        await Assertions.Expect(page.Locator("vigiloom-chart svg > g path[fill]:not([fill='none'])")).ToHaveCountAsync(2);
        await page.EvaluateAsync("""
            () => {
                const plot = document.querySelector('.time-series-chart [role=img] > div');
                const chart = window.echarts.getInstanceByDom(plot);
                chart.dispatchAction({ type: 'showTip', seriesIndex: 0, dataIndex: 0 });
            }
            """);
        await Assertions.Expect(page.Locator("figure [role=img]")).ToContainTextAsync("2026-10-31 20:00:00");
        await Assertions.Expect(page.Locator("figure tbody tr").First.Locator("td").First).ToHaveTextAsync("2026-10-31 20:00:00 -04:00");
        Assert.AreEqual("time", result.GetProperty("axis").GetString());
        Assert.IsFalse(result.GetProperty("connect").GetBoolean());
        Assert.AreEqual(result.GetProperty("availableWidth").GetInt32(), result.GetProperty("renderedWidth").GetInt32(), 2);
        System.Text.Json.JsonElement data = result.GetProperty("data");
        Assert.AreEqual(3, data.GetArrayLength());
        Assert.AreEqual(60000L, data[1][0].GetInt64() - data[0][0].GetInt64());
        Assert.AreEqual(43140000L, data[2][0].GetInt64() - data[1][0].GetInt64());
        Assert.AreEqual(System.Text.Json.JsonValueKind.Null, data[1][1].ValueKind);
    }

    private sealed class BrowserFactory(string connectionString, string setupSecret, TimeSpan? cookieLifetime = null, string? identityAddress = null, bool sliding = false, bool liveSettings = false) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Vigiloom"] = connectionString,
                ["Services:Identity:Url"] = identityAddress ?? "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1",
                ["Vigiloom:SetupToken"] = setupSecret,
                ["Vigiloom:Authentication:RequestsPerMinute"] = "100",
                ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Warning"
            }));
            builder.ConfigureServices(services => services.AddTransient<IStartupFilter, ChartHarnessStartupFilter>());
            if (liveSettings)
                builder.ConfigureTestServices(services => services.AddSingleton<IPingSettings>(new TestPingSettings()));
            if (cookieLifetime is { } lifetime)
                builder.ConfigureServices(services => services.PostConfigure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
                {
                    options.ExpireTimeSpan = lifetime;
                    options.SlidingExpiration = sliding;
                    if (sliding) return;
                    Func<CookieValidatePrincipalContext, Task> validate = options.Events.OnValidatePrincipal;
                    options.Events.OnValidatePrincipal = async context =>
                    {
                        await validate(context);
                        // The application's principal validator can explicitly renew a cookie.
                        context.ShouldRenew = false;
                    };
                }));
        }
    }
}
