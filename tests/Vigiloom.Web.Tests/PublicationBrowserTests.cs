extern alias ResourcesHost;
extern alias NetworkHost;
extern alias ObservabilityHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Vigiloom.Contracts.Network;
using NetworkHost::Vigiloom.Network.Domain;
using NetworkHost::Vigiloom.Network.Persistence;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ResourcesHost::Vigiloom.Resources.Domain;
using Vigiloom.Web.Tests.Fixtures;
using ObservabilityHost::Vigiloom.Observability.Domain;
using ObservabilityHost::Vigiloom.Observability.Persistence;
using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class PublicationBrowserTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Administrator_CanChooseServiceHistoryInBothRuntimes() => PublicationTestSite.ExecuteAsync(async (factory, resources, token) =>
    {
        factory.UseKestrel(0); factory.StartServer();
        var now = DateTimeOffset.UtcNow;
        var service = new ApplicationService(Guid.CreateVersion7(), "orders", "production", "Orders", "", now);
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        {
            db.ApplicationServices.Add(service);
            await db.SaveChangesAsync(token);
        }
        var url = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1487, Height = 1058 } });
        var page = await browserContext.NewPageAsync();
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync($"{url}/settings/publication/services/{service.Id:D}");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.Locator(".publication-editor[data-runtime='Server'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        Assert.AreEqual(0, await page.GetByText("包含簡易每日狀態歷史").CountAsync());
        await page.GetByLabel("公開（允許訪客查看）").CheckAsync();
        await page.GetByRole(AriaRole.Radio, new() { Name = "包含簡易每日狀態歷史", Exact = false }).CheckAsync();
        await page.GetByLabel("公開顯示名稱").FillAsync("Orders");
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設定" }).ClickAsync();
        await page.GetByText("公開設定已儲存。", new() { Exact = true }).WaitForAsync();
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
            Assert.AreEqual(PublicationPolicy.ServiceHistoryVersion, (await db.ApplicationServices.SingleAsync(x => x.Id == service.Id, token)).PublicPolicyVersion);
        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        await page.Locator(".publication-editor[data-runtime='WebAssembly'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        Assert.IsTrue(await page.GetByRole(AriaRole.Radio, new() { Name = "包含簡易每日狀態歷史", Exact = false }).IsCheckedAsync());
        await page.GetByRole(AriaRole.Radio, new() { Name = "包含狀態變更時間", Exact = false }).CheckAsync();
        await page.GetByText("也公開簡易狀態的變更時間。", new() { Exact = true }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設定" }).ClickAsync();
        await page.GetByText("公開設定已儲存。", new() { Exact = true }).WaitForAsync();
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
            Assert.AreEqual(PublicationPolicy.ServiceHistoryDetailsVersion, (await db.ApplicationServices.SingleAsync(x => x.Id == service.Id, token)).PublicPolicyVersion);
        await page.GetByRole(AriaRole.Radio, new() { Name = "僅顯示簡易狀態", Exact = false }).CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設定" }).ClickAsync();
        await page.GetByText("公開設定已儲存。", new() { Exact = true }).WaitForAsync();
        await using (var verify = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        {
            var saved = await verify.ApplicationServices.SingleAsync(x => x.Id == service.Id, token);
            Assert.AreEqual(PublicationPolicy.BaselineVersion, saved.PublicPolicyVersion);
            // Reproduce a committed publication whose post-commit confirmation failed.
            saved.SetPublication(true, "Orders", PublicationPolicy.ServiceHistoryVersion, DateTimeOffset.UtcNow);
            await verify.SaveChangesAsync(token);
        }
        await page.ReloadAsync();
        await page.Locator(".publication-editor[data-runtime='WebAssembly'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByText("公開歷史尚未就緒；訪客目前無法查看歷史，請稍後重新儲存設定。", new() { Exact = true }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設定" }).ClickAsync();
        await page.GetByText("公開設定已儲存。", new() { Exact = true }).WaitForAsync();
        Assert.AreEqual(0, await page.GetByText("公開歷史尚未就緒；訪客目前無法查看歷史，請稍後重新儲存設定。", new() { Exact = true }).CountAsync());
        var publicationPath = $"/settings/publication/services/{service.Id:D}";
        await page.GotoAsync($"{url}/culture/set?culture=en&returnUrl={Uri.EscapeDataString(publicationPath)}");
        await page.GetByLabel("Public display name", new() { Exact = true }).WaitForAsync();
        Assert.AreEqual("Orders", await page.GetByLabel("Public display name", new() { Exact = true }).InputValueAsync());
        await page.GetByRole(AriaRole.Radio, new() { Name = "Include daily status history", Exact = false }).WaitForAsync();
        await page.GotoAsync($"{url}/culture/set?culture=zh-Hans&returnUrl={Uri.EscapeDataString(publicationPath)}");
        await page.GetByLabel("公开显示名称", new() { Exact = true }).WaitForAsync();
        Assert.AreEqual("Orders", await page.GetByLabel("公开显示名称", new() { Exact = true }).InputValueAsync());
    }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Administrator_CanSelectTemplateAndKeepChoiceAcrossRuntimes() => PublicationTestSite.ExecuteAsync(async (factory, resources, token) =>
    {
        factory.UseKestrel(0); factory.StartServer();
        var now = DateTimeOffset.UtcNow;
        var device = new Device("Internal router", "router.example", false, now);
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        var first = new PublicTemplate("Default network", false, true, now);
        var second = new PublicTemplate("Alternative", true, false, now);
        first.SetDefault(true, now);
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        { db.PublicTemplates.AddRange(first, second); await db.SaveChangesAsync(token); }
        var url = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync();
        var page = await browserContext.NewPageAsync();
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync($"{url}/settings/publication/devices/{device.Id:D}");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.Locator(".publication-editor[data-runtime='Server'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        Assert.AreEqual(0, await page.GetByLabel("公開範本").CountAsync());
        await page.GetByLabel("公開（允許訪客查看）").CheckAsync();
        Assert.AreEqual(first.Id.ToString(), await page.GetByLabel("公開範本").InputValueAsync());
        await page.GetByLabel("公開範本").SelectOptionAsync(second.Id.ToString());
        await page.GetByLabel("公開顯示名稱").FillAsync("External network");
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設定" }).ClickAsync();
        await page.GetByText("公開設定已儲存。", new() { Exact = true }).WaitForAsync();
        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        await page.Locator(".publication-editor[data-runtime='WebAssembly'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        Assert.AreEqual(second.Id.ToString(), await page.GetByLabel("公開範本").InputValueAsync());
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        { var retired = await db.PublicTemplates.SingleAsync(x => x.Id == second.Id, token); retired.Retire(DateTimeOffset.UtcNow); await db.SaveChangesAsync(token); }
        await page.ReloadAsync();
        await page.Locator(".publication-editor[data-runtime='WebAssembly'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByText("已設定公開，但範本失效，目前訪客不可見", new() { Exact = false }).WaitForAsync();
        await page.GetByLabel("不公開（僅登入後可查看）").CheckAsync();
        Assert.AreEqual(0, await page.GetByLabel("公開範本").CountAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設定" }).ClickAsync();
        await page.GetByText("公開設定已儲存。", new() { Exact = true }).WaitForAsync();
        await using var verify = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
        var saved = await verify.Devices.SingleAsync(x => x.Id == device.Id, token);
        Assert.IsFalse(saved.IsPublic);
        Assert.AreEqual(second.Id, saved.PublicTemplateId);
    }, context.CancellationToken);

}
