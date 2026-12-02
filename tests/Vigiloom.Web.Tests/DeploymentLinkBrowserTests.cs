using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Devices;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Browser")]
[DoNotParallelize]
public sealed class DeploymentLinkBrowserTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Reader_SeesAttestedHostInBothRenderModes_AdministratorCanUseMobileSettings() => SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
    {
        using var identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
        var deviceId = Guid.CreateVersion7(); var serviceId = Guid.CreateVersion7(); var instanceId = Guid.CreateVersion7();
        var links = new DeploymentLinkPageTests.Links(serviceId, deviceId, instanceId);
        await links.CreateAsync(serviceId, new CreateDeploymentLink(deviceId, instanceId, "Verified configuration"), Guid.CreateVersion7(), token);
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Services:Identity:Url", identity.Address);
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Observability:Url", "http://observability");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDeploymentLinks>(); services.AddSingleton<IDeploymentLinks>(links);
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeploymentLinkPageTests.DeviceHandler(deviceId));
                services.AddHttpClient<RemoteApplicationManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeploymentLinkPageTests.ServiceHandler(serviceId));
                services.AddHttpClient<InstanceManagement>().ConfigurePrimaryHttpMessageHandler(() => new DeploymentLinkPageTests.InstanceHandler(serviceId, instanceId));
                services.AddHttpClient<ServiceQueries>().ConfigurePrimaryHttpMessageHandler(() => new DetailsHandler(serviceId));
            });
        });
        host.UseKestrel(0); host.StartServer();
        var url = host.ClientOptions.BaseAddress.ToString().TrimEnd('/');
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var readerContext = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 844 } });
        var page = await readerContext.NewPageAsync();
        // In deployment the Gateway routes this read to Observability; retain the real Web deployments endpoint.
        await page.RouteAsync($"**/api/v1/service-details/{serviceId:D}/", async route =>
        {
            var now = DateTimeOffset.UtcNow;
            await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(
                new Vigiloom.Contracts.Services.ServiceDetails(serviceId, "Orders", "orders", "test", "test", now, false, false, null, null, null, now)) });
        });
        await using var gate = await AutoRenderGate.HoldAsync(page);
        await page.GotoAsync($"{url}/services/{serviceId:D}");
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("reader");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.Locator(".service-overview[data-runtime='Server'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "查看關聯主機" }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Host", Exact = true }).WaitForAsync();
        await page.GetByText("Verified configuration", new() { Exact = true }).WaitForAsync();
        Assert.AreEqual(0, await page.GetByRole(AriaRole.Link, new() { Name = "管理部署關聯" }).CountAsync());
        await gate.ReleaseAsync();
        await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
        await page.ReloadAsync();
        await page.Locator(".service-overview[data-runtime='WebAssembly'][data-interactive='true']").WaitForAsync(new() { Timeout = 60000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "查看關聯主機" }).ClickAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Host", Exact = true }).WaitForAsync();
        Assert.IsTrue(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth"));

        await using var adminContext = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 844 } });
        var admin = await adminContext.NewPageAsync();
        await admin.GotoAsync($"{url}/settings");
        await admin.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await admin.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await admin.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await admin.GetByRole(AriaRole.Link, new() { Name = "部署關聯", Exact = true }).ClickAsync();
        await admin.GetByRole(AriaRole.Link, new() { Name = "Orders（prod）", Exact = true }).ClickAsync();
        var table = admin.GetByRole(AriaRole.Region, new() { Name = "部署關聯，可左右捲動" });
        await table.GetByText("Verified configuration", new() { Exact = true }).WaitForAsync();
        await admin.GetByText("左右滑動查看完整關聯資訊。", new() { Exact = true }).WaitForAsync();
        try
        {
            await admin.WaitForFunctionAsync("() => document.documentElement.scrollWidth <= innerWidth", null, new() { Timeout = 10000 });
        }
        catch (TimeoutException)
        {
            var overflow = await admin.EvaluateAsync<string>("""
                () => JSON.stringify({ width: innerWidth, scrollWidth: document.documentElement.scrollWidth,
                    elements: [...document.querySelectorAll('body *')].filter(e => {
                        const r = e.getBoundingClientRect();
                        return r.width > 0 && (r.right > innerWidth || r.left < 0) && !e.closest('.table-scroll');
                    }).slice(0, 10).map(e => ({ tag: e.tagName, id: e.id, className: e.className, right: e.getBoundingClientRect().right })) })
                """);
            Assert.Fail($"Mobile page still overflows: {overflow}");
        }
        Assert.IsTrue(await admin.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth"));
        Assert.IsTrue(await table.EvaluateAsync<bool>("e => e.scrollWidth > e.clientWidth && getComputedStyle(e).overflowX === 'auto'"));
        if (Environment.GetEnvironmentVariable("VIGILOOM_DEPLOYMENT_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
        {
            Directory.CreateDirectory(evidence);
            await admin.ScreenshotAsync(new() { Path = Path.Combine(evidence, "deployment-mobile.png"), FullPage = true });
            await admin.SetViewportSizeAsync(1486, 1058);
            await admin.ScreenshotAsync(new() { Path = Path.Combine(evidence, "deployment-desktop.png"), FullPage = true });
        }
    }, context.CancellationToken);

    private sealed class DetailsHandler(Guid serviceId) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath == $"/internal/v1/services/{serviceId:D}")
            {
                var now = DateTimeOffset.UtcNow;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new Vigiloom.Contracts.Services.ServiceDetails(serviceId, "Orders", "orders", "test", "test", now, false, false, null, null, null, now))
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
