extern alias ResourcesHost;
extern alias NetworkHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Playwright;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using NetworkHost::Vigiloom.Network.Persistence;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[DoNotParallelize]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
public sealed class TemplateManagerBrowserTests(TestContext context)
{
    [TestMethod]
    public Task TemplatePreviewShowsAffectedDeviceBeforeConfirming() => PublicationTestSite.ExecuteAsync(async (host, resources, token) =>
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PublicTemplate template = new("Network history", true, true, now, 7);
        template.ConfirmHistorySince(now.AddDays(-3));
        Device device = new("Internal router", "router.example", false, now);
        device.SetTemplatePublication(template.Id, false, now);
        device.ConfirmPublicSince(now.AddDays(-3));
        await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        {
            db.PublicTemplates.Add(template); await db.SaveChangesAsync(token);
            db.Devices.Add(device); await db.SaveChangesAsync(token);
        }
        host.UseKestrel(0); host.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync();
        IPage page = await browserContext.NewPageAsync();
        await page.GotoAsync(host.ClientOptions.BaseAddress.ToString().TrimEnd('/') + "/settings/publication");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Network history" }).GetByRole(AriaRole.Link, new() { Name = "編輯" }).ClickAsync();
        await page.GetByLabel("公開歷史天數").FillAsync("3");
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        ILocator editor = page.Locator("[aria-labelledby=template-title]");
        await Assertions.Expect(editor).ToContainTextAsync("1 台設備使用此範本");
        await Assertions.Expect(page.Locator("dialog[open] [role=dialog], dialog[open] table")).ToHaveCountAsync(0);
        await Assertions.Expect(editor.Locator("details ul")).ToBeHiddenAsync();
        await editor.Locator("details summary").ClickAsync();
        await Assertions.Expect(editor.Locator("details ul")).ToContainTextAsync(device.Name);
        await editor.GetByRole(AriaRole.Button, new() { Name = "確認變更" }).ClickAsync();
        await page.WaitForURLAsync("**/settings/publication");
        await using ResourcesDbContext verify = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
        Assert.AreEqual(3, (await verify.PublicTemplates.AsNoTracking().SingleAsync(item => item.Id == template.Id, token)).HistoryDays);
    }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task AdministratorCreatesAndEditsPublicTemplates() => PublicationTestSite.ExecuteAsync(async (host, resources, token) =>
    {
        host.UseKestrel(0); host.StartServer();
        string url = host.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext browserContext = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1487, Height = 1058 } });
        IPage page = await browserContext.NewPageAsync();
        await page.GotoAsync($"{url}/settings/publication");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "新增範本" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "新增範本" })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("dialog[open] [role=dialog], dialog[open] table")).ToHaveCountAsync(0);
        await page.Keyboard.PressAsync("Escape");
        await page.WaitForURLAsync("**/settings/publication");
        await page.GetByRole(AriaRole.Link, new() { Name = "新增範本" }).ClickAsync();
        await page.GetByLabel("範本名稱").FillAsync("Alpha");
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
        await page.WaitForURLAsync("**/settings/publication");
        ILocator row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Alpha" });
        await Assertions.Expect(row).ToBeVisibleAsync();
        ILocator setDefault = row.GetByRole(AriaRole.Button, new() { Name = "設為預設" });
        if (await setDefault.CountAsync() > 0) await setDefault.ClickAsync();
        await Assertions.Expect(row.GetByText("預設", new() { Exact = true })).ToBeVisibleAsync();
        await row.GetByRole(AriaRole.Link, new() { Name = "編輯" }).ClickAsync();
        await page.SetViewportSizeAsync(390, 844);
        await page.WaitForFunctionAsync("() => document.documentElement.scrollWidth <= innerWidth");
        await page.GetByLabel("顯示量測時間").CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "確認變更" }).ClickAsync();
        await page.WaitForURLAsync("**/settings/publication");
        await using ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
        Assert.IsTrue((await db.PublicTemplates.AsNoTracking().SingleAsync(item => item.Name == "Alpha", token)).ShowObservedAt);
    }, context.CancellationToken);
}
