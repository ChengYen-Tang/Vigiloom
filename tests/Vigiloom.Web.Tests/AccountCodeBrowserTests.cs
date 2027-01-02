using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Playwright;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
public sealed class AccountCodeBrowserTests(TestContext context)
{
    [TestMethod]
    public Task CreateAndResetCodesSupportCopyAndFieldSelection() =>
        IdentityCases.ExecuteAsync(async (identity, token) =>
        {
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Hangfire:Enabled", "false");
            });
            web.UseKestrel(0);
            web.StartServer();
            using IPlaywright playwright = await Playwright.CreateAsync();
            await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            IPage page = await browser.NewPageAsync();
            string users = new Uri(web.ClientOptions.BaseAddress, "/account/manage").AbsoluteUri;
            await page.GotoAsync(users);
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
            await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "新增帳號" }).ClickAsync();
            await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("copy-reader");
            await page.GetByRole(AriaRole.Button, new() { Name = "儲存" }).ClickAsync();

            ILocator code = page.GetByLabel("一次性設定密碼代碼");
            ILocator copy = page.GetByRole(AriaRole.Button, new() { Name = "複製代碼" });
            ILocator feedback = page.Locator("[data-copy-feedback]");
            await Assertions.Expect(code).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Control+a");
            await AssertSelectedAsync();
            // Keep the temporary account code inside the isolated browser.
            await page.EvaluateAsync("""
                () => Object.defineProperty(navigator, "clipboard", { value: {
                    writeText: async text => { window.matchesCode = text === document.querySelector("textarea[readonly]").value; }
                }})
                """);
            await copy.ClickAsync();
            await Assertions.Expect(feedback).ToHaveTextAsync("已複製");
            Assert.IsTrue(await page.EvaluateAsync<bool>("window.matchesCode"));

            await page.SetViewportSizeAsync(390, 844);
            await page.GotoAsync(users);
            await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "copy-reader" }).GetByRole(AriaRole.Link).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "產生密碼重設代碼" }).ClickAsync();
            await Assertions.Expect(code).ToBeFocusedAsync();
            await page.EvaluateAsync("""
                () => {
                    Object.defineProperty(navigator, "clipboard", { value: undefined });
                    document.execCommand = () => false;
                }
                """);
            await copy.PressAsync("Enter");
            await Assertions.Expect(feedback).ToHaveTextAsync("請手動複製代碼");
            await AssertSelectedAsync();

            async Task AssertSelectedAsync()
            {
                await Assertions.Expect(code).ToBeFocusedAsync();
                Assert.IsTrue(await code.EvaluateAsync<bool>(
                    "field => field.value.length > 0 && field.selectionStart === 0 && field.selectionEnd === field.value.length"));
            }
        }, context.CancellationToken);
}
