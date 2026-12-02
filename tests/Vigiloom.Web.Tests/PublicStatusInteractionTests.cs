using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Browser")]
public sealed class PublicStatusInteractionTests(TestContext context)
{
    [TestMethod]
    public async Task AnonymousCanExplorePublishedStatusInBothRuntimes()
    {
        var token = context.CancellationToken;
        var data = new Status();
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseUrls("http://127.0.0.1:0");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services => { services.RemoveAll<IPublicStatusClient>(); services.AddSingleton<IPublicStatusClient>(data); });
        });
        web.UseKestrel(0); web.StartServer();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var browserContext = await browser.NewContextAsync();
        var page = await browserContext.NewPageAsync();
        await page.RouteAsync("**/api/v1/public/**", async route =>
        {
            var uri = new Uri(route.Request.Url);
            var search = QueryHelpers.ParseQuery(uri.Query).TryGetValue("search", out var values) ? values.FirstOrDefault() : null;
            var path = uri.AbsolutePath;
            object? result = path switch
            {
                "/api/v1/public/groups" => await data.GroupsAsync(search, 1, token),
                var p when p.EndsWith("/history/periods", StringComparison.Ordinal) => await data.ServicePeriodsAsync(data.ServiceId, default, default, token),
                var p when p.Contains("/services/", StringComparison.Ordinal) && p.EndsWith("/history", StringComparison.Ordinal) => await data.ServiceHistoryAsync(data.ServiceId, default, default, token),
                var p when p.Contains("/devices/", StringComparison.Ordinal) && p.EndsWith("/history", StringComparison.Ordinal) => await data.DeviceHistoryAsync(data.DeviceId, default, default, token),
                var p when p.EndsWith("/devices", StringComparison.Ordinal) => await data.DevicesAsync(search, 1, null, token),
                var p when p.EndsWith("/services", StringComparison.Ordinal) => await data.ServicesAsync(search, 1, null, token),
                var p when p.EndsWith($"/groups/{data.GroupId:D}", StringComparison.Ordinal) => await data.GroupAsync(data.GroupId, token),
                var p when p.EndsWith($"/devices/{data.DeviceId:D}", StringComparison.Ordinal) => await data.DeviceAsync(data.DeviceId, token),
                var p when p.EndsWith($"/services/{data.ServiceId:D}", StringComparison.Ordinal) => await data.ServiceAsync(data.ServiceId, token),
                _ => null
            };
            if (result is null) await route.FulfillAsync(new() { Status = 404 });
            else await route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(result) });
        });
        var streamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeServiceStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.RouteAsync("**/api/v1/public/services/*/events", async route =>
        {
            await closeServiceStream.Task.WaitAsync(token);
            try { await route.FulfillAsync(new() { ContentType = "text/event-stream", Body = ": closed\n\n" }); }
            catch (PlaywrightException) { /* The browser closes this stream when selecting a device. */ }
        });
        await page.RouteAsync("**/api/v1/public/devices/*/events", async route =>
        {
            streamConnected.TrySetResult();
            await revoke.Task.WaitAsync(token);
            await route.FulfillAsync(new() { ContentType = "text/event-stream", Body = "event: unavailable\ndata: {}\n\n" });
        });
        try
        {
            await using var gate = await AutoRenderGate.HoldAsync(page);
            await page.GotoAsync(web.ClientOptions.BaseAddress.ToString());
            await page.Locator(".public-status[data-runtime='Server']").WaitForAsync(new() { Timeout = 60000 });
            await Assertions.Expect(page.Locator(".public-rows li").Filter(new() { HasText = "Public network" }).Locator(".public-state")).ToHaveTextAsync("正常");
            await page.GetByRole(AriaRole.Button, new() { Name = "External group", Exact = false }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Public service", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Heading, new() { Name = "Public service", Exact = true }).WaitForAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "登入後查看服務詳情" })).ToHaveAttributeAsync("href", $"/services/{data.ServiceId:D}");
            ILocator range = page.Locator("#public-history-range");
            await Assertions.Expect(range.Locator("option[value='90']")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator("#device-history-range-hint")).ToHaveCountAsync(0);
            await page.GetByRole(AriaRole.Button, new() { Name = "Public network", Exact = false }).ClickAsync();
            closeServiceStream.TrySetResult();
            await page.GetByRole(AriaRole.Heading, new() { Name = "Public network", Exact = true }).WaitForAsync();
            await Assertions.Expect(range).ToHaveAttributeAsync("aria-describedby", "device-history-range-hint");
            await Assertions.Expect(page.Locator("#device-history-range-hint")).ToContainTextAsync("7 天");
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "登入後查看設備詳情" })).ToHaveAttributeAsync("href", $"/devices/{data.DeviceId:D}");
            await streamConnected.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            data.ShowDevice = false;
            revoke.TrySetResult();
            await page.GetByRole(AriaRole.Button, new() { Name = "Public network", Exact = false }).WaitForAsync(new() { State = WaitForSelectorState.Hidden });
            await page.GetByRole(AriaRole.Heading, new() { Name = "Public network", Exact = true }).WaitForAsync(new() { State = WaitForSelectorState.Hidden });
            await gate.ReleaseAsync();
            await AutoRenderGate.WaitForWebAssemblyCachedAsync(page);
            closeServiceStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            streamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            revoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            data.ShowDevice = true;
            await page.ReloadAsync();
            await page.Locator(".public-status[data-runtime='WebAssembly']").WaitForAsync(new() { Timeout = 60000 });
            await page.GetByRole(AriaRole.Button, new() { Name = "Public service", Exact = true }).WaitForAsync();
            ILocator day = page.Locator(".history-day").First;
            await day.ClickAsync();
            await Assertions.Expect(day).ToHaveAttributeAsync("aria-pressed", "true");
            await page.GetByRole(AriaRole.Button, new() { Name = "Public network", Exact = false }).ClickAsync();
            closeServiceStream.TrySetResult();
            await page.GetByRole(AriaRole.Heading, new() { Name = "Public network", Exact = true }).WaitForAsync();
            await Assertions.Expect(day).ToHaveAttributeAsync("aria-pressed", "false");
            await streamConnected.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            data.ShowDevice = false;
            revoke.TrySetResult();
            await page.GetByRole(AriaRole.Button, new() { Name = "Public network", Exact = false }).WaitForAsync(new() { State = WaitForSelectorState.Hidden });
            await page.GetByRole(AriaRole.Heading, new() { Name = "Public network", Exact = true }).WaitForAsync(new() { State = WaitForSelectorState.Hidden });
            await page.GetByLabel("搜尋公開名稱").FillAsync("no-match");
            await page.GetByRole(AriaRole.Button, new() { Name = "搜尋", Exact = true }).ClickAsync();
            await page.GetByText("找不到符合「no-match」的服務。", new() { Exact = true }).WaitForAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "External group", Exact = false }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "全部公開項目" }).ClickAsync();
            await Assertions.Expect(page.GetByLabel("搜尋公開名稱")).ToHaveValueAsync("no-match");
            await page.GetByText("找不到符合「no-match」的服務。", new() { Exact = true }).WaitForAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "清除搜尋" }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Public service", Exact = true }).WaitForAsync();
        }
        finally
        {
            revoke.TrySetResult();
            closeServiceStream.TrySetResult();
        }
    }

    private sealed class Status : IPublicStatusClient
    {
        public Guid GroupId { get; } = Guid.CreateVersion7();
        public Guid DeviceId { get; } = Guid.CreateVersion7();
        public Guid ServiceId { get; } = Guid.CreateVersion7();
        public bool ShowDevice { get; set; } = true;
        private PublicGroup Group => new(GroupId, "External group", ShowDevice ? 1 : 0, 1);
        private PublicDevice Device => new(DeviceId, "Public network", "Operational", 12, DateTimeOffset.UtcNow, HasPublicHistory: true);
        private PublicService Service => new(ServiceId, "Public service", "Healthy");
        public Task<PublicPage<PublicGroup>> GroupsAsync(string? search, int page, CancellationToken cancellationToken) => Task.FromResult(new PublicPage<PublicGroup>([Group], page, false));
        public Task<PublicGroup?> GroupAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<PublicGroup?>(id == GroupId ? Group : null);
        public Task<PublicPage<PublicDevice>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken cancellationToken) => Task.FromResult(new PublicPage<PublicDevice>(ShowDevice && Matches(Device.Name, search) ? [Device] : [], page, false));
        public Task<PublicDevice?> DeviceAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<PublicDevice?>(ShowDevice && id == DeviceId ? Device : null);
        public Task<PublicPage<PublicService>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken cancellationToken) => Task.FromResult(new PublicPage<PublicService>(Matches(Service.Name, search) ? [Service] : [], page, false));
        public Task<PublicService?> ServiceAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<PublicService?>(id == ServiceId ? Service : null);
        public Task<PublicDeviceHistory?> DeviceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) => Task.FromResult<PublicDeviceHistory?>(new([]));
        public Task<PublicServiceHistory?> ServiceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            DateTimeOffset yesterday = DateTime.UtcNow.Date.AddDays(-1);
            return Task.FromResult<PublicServiceHistory?>(new([new(yesterday, yesterday.AddDays(1), "Healthy", 1, 1)]));
        }
        public Task<PublicServiceHealthPeriods?> ServicePeriodsAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) => Task.FromResult<PublicServiceHealthPeriods?>(new([], DateTimeOffset.UtcNow));
        private static bool Matches(string value, string? search) => string.IsNullOrWhiteSpace(search) || value.Contains(search, StringComparison.OrdinalIgnoreCase);
    }
}
