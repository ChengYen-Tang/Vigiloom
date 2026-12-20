extern alias ResourcesHost;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Vigiloom.Contracts.Publishing;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;
using Vigiloom.Web.Tests.Fixtures;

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
    public Task Administrator_CanPublishServiceUsingItsExistingName() => PublicationTestSite.ExecuteAsync(async (factory, resources, token) =>
    {
        factory.UseKestrel(0);
        factory.StartServer();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ApplicationService service = new(Guid.CreateVersion7(), "orders", "production", "Orders", "", now);
        IDbContextFactory<ResourcesDbContext> contexts = resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            db.ApplicationServices.Add(service);
            await db.SaveChangesAsync(token);
        }

        string url = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IPage page = await browser.NewPageAsync();
        await OpenPublicationAsync(page, $"{url}/settings/publication/services/{service.Id:D}");
        await page.GetByLabel("公開", new() { Exact = true }).CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
        await page.WaitForURLAsync($"{url}/services/{service.Id:D}");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Orders", Exact = true })).ToBeVisibleAsync();

        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        ApplicationService saved = await verify.ApplicationServices.SingleAsync(x => x.Id == service.Id, token);
        Assert.IsTrue(saved.IsPublic);
        Assert.AreEqual("Orders", saved.DisplayName);
        Assert.AreEqual(PublicationPolicy.ServiceHistoryDetailsVersion, saved.PublicPolicyVersion);
    }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Administrator_CanSelectTemplateAndRevokePublication() => PublicationTestSite.ExecuteAsync(async (factory, resources, token) =>
    {
        factory.UseKestrel(0);
        factory.StartServer();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Device device = new("Router", "router.example", false, now);
        PublicTemplate template = new("Network template", true, false, now);
        IDbContextFactory<ResourcesDbContext> contexts = resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            db.Devices.Add(device);
            db.PublicTemplates.Add(template);
            await db.SaveChangesAsync(token);
        }

        string url = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        string publicationUrl = $"{url}/settings/publication/devices/{device.Id:D}";
        string deviceUrl = $"{url}/devices/{device.Id:D}";
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IPage page = await browser.NewPageAsync();
        await OpenPublicationAsync(page, publicationUrl);
        await page.GotoAsync($"{deviceUrl}?tab=device&edit=true");
        ILocator editor = page.Locator("form.device-editor");
        ILocator templateSelect = editor.Locator("select[name='Input.Template']");
        Assert.IsFalse(await templateSelect.IsVisibleAsync());
        await editor.Locator("#device-name").FillAsync("Router north");
        await editor.Locator(".device-visibility").SelectOptionAsync("public");
        await templateSelect.SelectOptionAsync(template.Id.ToString("D"));
        await editor.GetByRole(AriaRole.Button, new() { Name = "預覽" }).ClickAsync();
        await editor.GetByText("Router north", new() { Exact = true }).WaitForAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(1);
        ILocator preview = editor.Locator("[data-device-preview]");
        await Assertions.Expect(preview).ToBeFocusedAsync();
        await editor.Locator("#device-name").FillAsync("Router");
        await Assertions.Expect(preview).ToHaveCountAsync(0);
        await editor.Locator("#device-name").FillAsync("Router north");
        await editor.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).WaitForAsync();
        Assert.AreEqual(template.Id.ToString("D"), await templateSelect.InputValueAsync());
        await using (ResourcesDbContext pending = await contexts.CreateDbContextAsync(token))
            Assert.IsFalse(await pending.Devices.AnyAsync(x => x.IsPublic, token));
        await editor.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
        await page.WaitForURLAsync($"{deviceUrl}?tab=device");

        await page.GotoAsync(publicationUrl);
        Assert.IsTrue(await page.GetByLabel("公開", new() { Exact = true }).IsCheckedAsync());
        Assert.AreEqual(template.Id.ToString("D"), await page.Locator("form.visibility-form select").InputValueAsync());
        await page.GetByLabel("公開", new() { Exact = true }).UncheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
        await page.WaitForURLAsync(deviceUrl);

        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        Device saved = await verify.Devices.SingleAsync(x => x.Id == device.Id, token);
        Assert.IsFalse(saved.IsPublic);
        Assert.AreEqual("Router north", saved.Name);
        Assert.AreEqual(template.Id, saved.PublicTemplateId);
    }, context.CancellationToken);

    private static async Task OpenPublicationAsync(IPage page, string url)
    {
        await page.GotoAsync(url);
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Checkbox, new() { Name = "公開", Exact = true }).WaitForAsync();
        Assert.AreEqual(0, await page.GetByLabel("公開顯示名稱").CountAsync());
    }
}
