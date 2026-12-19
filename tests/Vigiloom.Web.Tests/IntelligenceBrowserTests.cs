extern alias SecurityHost;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using SecurityHost::Vigiloom.Security.Domain.Intelligence;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class IntelligenceBrowserTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task SourceSettings_WorkAtDesktopAndMobileWidths() => IntelligenceTestSite.ExecuteAsync(async (factory, security, identity, token) =>
    {
        factory.UseKestrel(0);
        factory.StartServer();
        IntelligenceSource source = new() { Key = "cisa-kev", Enabled = true, LastError = "Import timed out", LastCheckedAt = DateTimeOffset.UtcNow };
        await using (SecurityAnalysisDbContext db = await security.Services.GetRequiredService<IDbContextFactory<SecurityAnalysisDbContext>>().CreateDbContextAsync(token))
        {
            db.IntelligenceSources.Add(source);
            await db.SaveChangesAsync(token);
        }
        string url = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true, ExecutablePath = Environment.GetEnvironmentVariable("VIGILOOM_BROWSER_EXECUTABLE") });
        await using IBrowserContext browserContext = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 1024 } });
        IPage? page = await browserContext.NewPageAsync();
        List<string> errors = new();
        page.PageError += (_, error) => errors.Add(error);
        await page.GotoAsync(url + "/settings/intelligence?settingsSearch=情報");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = "規則與情報來源", Exact = true }).WaitForAsync();
        await Assertions.Expect(page.GetByText("更新失敗", new() { Exact = true }).First).ToBeVisibleAsync();
        string sourcePath = $"/settings/intelligence?source={source.Id:D}";
        await page.Locator($"a[href$='source={source.Id:D}']").ClickAsync();
        ILocator editor = page.Locator("[aria-labelledby=intelligence-edit]");
        await Assertions.Expect(editor).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("dialog[data-workspace-dialog] .record-table")).ToHaveCountAsync(0);
        await editor.Locator("input[name='Input.Interval']").FillAsync("43200");
        await Assertions.Expect(editor.Locator(".detail-note")).ToContainTextAsync("Import timed out");
        await editor.Locator("summary").Filter(new() { HasText = "匯入上限" }).ClickAsync();
        await Assertions.Expect(editor.Locator("input[name='Input.Bytes']")).ToHaveAttributeAsync("max", "67108864");
        await editor.Locator("input[name='Input.Bytes']").FillAsync("1572864");
        await editor.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
        await page.WaitForURLAsync("**/settings/intelligence?page=1&settingsSearch=*");
        Assert.Contains("settingsSearch=情報", Uri.UnescapeDataString(page.Url));
        await page.SetViewportSizeAsync(390, 844);
        ILocator sources = page.Locator(".record-table");
        await Assertions.Expect(sources).ToBeVisibleAsync();
        Assert.IsTrue(await sources.EvaluateAsync<bool>("table => table.scrollWidth <= table.clientWidth"));
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "intelligence-mobile.png") });
        foreach ((string language, string label) in new[] { ("en", "Update interval (s)"), ("zh-Hans", "更新间隔（秒）") })
        {
            await page.GotoAsync($"{url}/culture/set?culture={language}&returnUrl={Uri.EscapeDataString(sourcePath)}");
            await Assertions.Expect(editor.GetByLabel(label)).ToHaveValueAsync("43200");
            await page.WaitForFunctionAsync("() => document.documentElement.scrollWidth <= innerWidth");
        }
        Assert.IsEmpty(errors);
    }, context.CancellationToken);
}
