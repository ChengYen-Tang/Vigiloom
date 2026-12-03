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
    public Task PreviewReflectsPublishedHistoryWindow() => PublicationTestSite.ExecuteAsync(async (host, resources, token) =>
    {
        var now = DateTimeOffset.UtcNow;
        var template = new PublicTemplate("Network history", true, true, now, 7);
        template.ConfirmHistorySince(now.AddDays(-3));
        var device = new Device("Internal router", "router.example", false, now);
        device.SetTemplatePublication("Public network", template.Id, false, now);
        device.ConfirmPublicSince(now.AddDays(-3));
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        {
            db.PublicTemplates.Add(template); await db.SaveChangesAsync(token);
            db.Devices.Add(device); await db.SaveChangesAsync(token);
        }
        host.UseKestrel(0); host.StartServer();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync();
        var page = await browserContext.NewPageAsync();
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync(host.ClientOptions.BaseAddress.ToString().TrimEnd('/') + "/settings/publication-templates");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.Locator(".templates[data-runtime='Server'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Network history" }).GetByRole(AriaRole.Button, new() { Name = "編輯" }).ClickAsync();
        await page.GetByLabel("歷史平均延遲").SelectOptionAsync("3");
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        ILocator impact = page.Locator(".impact-list");
        await Assertions.Expect(impact.Locator("summary")).ToHaveTextAsync("受影響設備 (1)");
        await Assertions.Expect(impact.Locator("ul")).ToBeHiddenAsync();
        await impact.Locator("summary").ClickAsync();
        await Assertions.Expect(impact.GetByText("Internal router", new() { Exact = false })).ToBeVisibleAsync();
        await Assertions.Expect(impact.GetByRole(AriaRole.Navigation)).ToHaveCountAsync(0);
        await impact.Locator("summary").ClickAsync();
        await page.Locator(".history-comparison").GetByText("12.34 ms", new() { Exact = false }).First.WaitForAsync();
        await page.Locator(".history-comparison > div").Last.GetByText("12.34 ms", new() { Exact = false }).WaitForAsync();
        Assert.DoesNotContain(device.Address, await page.Locator(".history-comparison").InnerTextAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "返回修改" }).ClickAsync();
        await page.GetByLabel("歷史平均延遲").SelectOptionAsync("1");
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        await page.Locator(".history-comparison").GetByText("此範圍沒有可顯示的歷史資料。", new() { Exact = true }).WaitForAsync();
        await page.GotoAsync(host.ClientOptions.BaseAddress.ToString().TrimEnd('/') + $"/settings/publication/devices/{device.Id:D}");
        await page.Locator(".publication-editor[data-runtime='Server'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByText("最新歷史：", new() { Exact = false }).WaitForAsync();
        var preview = await page.Locator(".publication-editor aside").InnerTextAsync();
        Assert.Contains("12.34 ms", preview);
        Assert.DoesNotContain(device.Address, preview);

        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.GotoAsync(host.ClientOptions.BaseAddress.ToString().TrimEnd('/') + "/settings/publication-templates");
        await page.Locator(".templates[data-runtime='WebAssembly'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Network history" }).GetByRole(AriaRole.Button, new() { Name = "編輯" }).ClickAsync();
        await page.GetByLabel("歷史平均延遲").SelectOptionAsync("3");
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        await page.Locator(".history-comparison").GetByText("12.34 ms", new() { Exact = false }).First.WaitForAsync();
        await page.Locator(".history-comparison > div").Last.GetByText("12.34 ms", new() { Exact = false }).WaitForAsync();
        Assert.DoesNotContain(device.Address, await page.Locator(".history-comparison").InnerTextAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "返回修改" }).ClickAsync();
        await page.GetByLabel("歷史平均延遲").SelectOptionAsync("1");
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        await page.Locator(".history-comparison").GetByText("此範圍沒有可顯示的歷史資料。", new() { Exact = true }).WaitForAsync();
    }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Administrator_ManagesTemplatesInBothRuntimes() => PublicationTestSite.ExecuteAsync(async (host, resources, token) =>
    {
        host.UseKestrel(0); host.StartServer();
        var url = host.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1487, Height = 1058 } });
        var page = await browserContext.NewPageAsync();
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync($"{url}/settings/publication-templates");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.Locator(".templates[data-runtime='Server'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByText("尚無公開範本", new() { Exact = false }).WaitForAsync();
        await CreateAsync("Alpha");
        var alpha = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Alpha" });
        await alpha.GetByRole(AriaRole.Button, new() { Name = "設為預設" }).ClickAsync();
        await page.GetByText("預設範本已更新。", new() { Exact = true }).WaitForAsync();
        await CreateAsync("Beta");
        alpha = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Alpha" });
        await alpha.GetByRole(AriaRole.Button, new() { Name = "編輯" }).ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = "編輯範本", Exact = true }).WaitForAsync();
        string accent = await page.Locator(".panel-heading button").EvaluateAsync<string>("element => getComputedStyle(element).backgroundColor");
        ILocator deleteButton = alpha.GetByRole(AriaRole.Button, new() { Name = "刪除" });
        await Assertions.Expect(deleteButton).ToHaveCSSAsync("color", accent);
        await Assertions.Expect(deleteButton).Not.ToHaveCSSAsync("background-color", accent);
        var evidence = Environment.GetEnvironmentVariable("VIGILOOM_TEMPLATE_UI_EVIDENCE_DIR");
        if (!string.IsNullOrEmpty(evidence))
        {
            Directory.CreateDirectory(evidence);
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "desktop.png") });
        }
        await page.SetViewportSizeAsync(390, 844);
        await page.WaitForFunctionAsync("() => document.documentElement.scrollWidth <= innerWidth");
        Assert.IsTrue(await page.GetByText("左右滑動以查看設備數與操作。", new() { Exact = true }).IsVisibleAsync());
        if (!string.IsNullOrEmpty(evidence)) await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "mobile.png") });
        await page.SetViewportSizeAsync(1487, 1058);
        await page.GetByLabel("延遲時間").CheckAsync();
        await page.GetByLabel("歷史平均延遲").SelectOptionAsync("3");
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        await page.GetByText("確認變更", new() { Exact = true }).WaitForAsync();
        await page.GetByText("歷史平均延遲：不公開 → 最近 3 天。", new() { Exact = true }).WaitForAsync();
        await page.GetByText("從變更生效時開始累積可公開資料", new() { Exact = false }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "確認儲存" }).ClickAsync();
        await page.GetByText("範本已更新。", new() { Exact = true }).WaitForAsync();
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        { var saved = await db.PublicTemplates.AsNoTracking().SingleAsync(x => x.Name == "Alpha", token); Assert.AreEqual(3, saved.HistoryDays); Assert.AreNotEqual(PublicTemplate.PendingHistorySince, saved.HistorySince); }
        alpha = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Alpha" });
        await alpha.GetByRole(AriaRole.Button, new() { Name = "刪除" }).ClickAsync();
        await page.GetByLabel("替代預設範本").SelectOptionAsync(new SelectOptionValue { Label = "Beta" });
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽影響" }).ClickAsync();
        await page.GetByText("替代預設：Beta", new() { Exact = false }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "確認刪除" }).ClickAsync();
        await page.GetByText("範本已刪除。", new() { Exact = true }).WaitForAsync();
        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        await page.Locator(".templates[data-runtime='WebAssembly'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Beta" }).GetByText("預設", new() { Exact = true }).WaitForAsync();
        await CreateAsync("Gamma", 7);
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Gamma" }).WaitForAsync();
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Gamma" }).GetByText("歷史平均延遲（7 天）", new() { Exact = false }).WaitForAsync();
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Gamma" }).GetByRole(AriaRole.Button, new() { Name = "設為預設" }).ClickAsync();
        await page.GetByText("預設範本已更新。", new() { Exact = true }).WaitForAsync();
        var beta = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Beta" });
        await beta.GetByRole(AriaRole.Button, new() { Name = "編輯" }).ClickAsync();
        await page.GetByLabel("觀測時間").CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽變更" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "確認儲存" }).ClickAsync();
        await page.GetByText("範本已更新。", new() { Exact = true }).WaitForAsync();
        beta = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Beta" });
        await beta.GetByRole(AriaRole.Button, new() { Name = "刪除" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "預覽影響" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "確認刪除" }).ClickAsync();
        await page.GetByText("範本已刪除。", new() { Exact = true }).WaitForAsync();

        const string templatePath = "/settings/publication-templates";
        await page.GotoAsync($"{url}/culture/set?culture=en&returnUrl={Uri.EscapeDataString(templatePath)}");
        var gamma = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Gamma" });
        await gamma.GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true }).ClickAsync();
        Assert.AreEqual("Gamma", await page.GetByLabel("Template name", new() { Exact = true }).InputValueAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "Preview changes", Exact = true }).ClickAsync();
        await page.GetByText("Confirm changes", new() { Exact = true }).WaitForAsync();
        await page.GotoAsync($"{url}/culture/set?culture=zh-Hans&returnUrl={Uri.EscapeDataString(templatePath)}");
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Gamma" }).GetByRole(AriaRole.Button, new() { Name = "编辑", Exact = true }).ClickAsync();
        Assert.AreEqual("Gamma", await page.GetByLabel("模板名称", new() { Exact = true }).InputValueAsync());

        async Task CreateAsync(string name, int days = 0)
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "新增範本" }).ClickAsync();
            await page.GetByLabel("範本名稱").FillAsync(name);
            if (days > 0) await page.GetByLabel("歷史平均延遲").SelectOptionAsync(days.ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "建立範本" }).ClickAsync();
            await page.GetByText("範本已建立。", new() { Exact = true }).WaitForAsync();
        }
    }, context.CancellationToken);
}
