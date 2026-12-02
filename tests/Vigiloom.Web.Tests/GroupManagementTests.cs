extern alias ResourcesHost;

using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Playwright;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using ResourcesHost::Vigiloom.Resources.Persistence;
using ResourcesHost::Vigiloom.Resources.Domain;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class GroupManagementTests(TestContext context)
{
    [TestMethod]
    [TestCategory("Browser")]
    public Task GroupPagesRetainInputAndUpdateMembershipThroughResources() => PublicationTestSite.ExecuteAsync(async (web, resources, token) =>
    {
        using var groupWeb = web.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient<PublicObservationClient>().ConfigurePrimaryHttpMessageHandler(() => new UnknownObservation())));
        using var client = groupWeb.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using (var loginPage = await client.GetAsync("/account/login", token))
        {
            var fields = await FieldsAsync(loginPage, "login", token);
            fields["Input.UserName"] = "admin";
            fields["Input.Password"] = "Strong-Password-123";
            using var login = await client.PostAsync("/account/login", new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
        }
        var actor = Guid.CreateVersion7();
        await using var scope = groupWeb.Services.CreateAsyncScope();
        var groups = scope.ServiceProvider.GetRequiredService<IGroupManagement>();
        var devices = scope.ServiceProvider.GetRequiredService<IDeviceManagement>();
        var created = await groups.CreateAsync(new GroupInput("Office", "Test"), actor, token);
        Assert.AreEqual(GroupResultStatus.Success, created.Status);
        var group = created.Group!;
        var device = await devices.CreateAsync(new DeviceInput("Router", "router.example", [], false), actor, token);
        Assert.IsNotNull(device.Device);
        using (var edit = await client.GetAsync("/groups/new", token))
        {
            var fields = await FieldsAsync(edit, "group-edit", token);
            fields["Input.Name"] = "Office";
            fields["Input.Description"] = "Original description";
            using var duplicate = await client.PostAsync("/groups/new", new FormUrlEncodedContent(fields), token);
            var document = await new HtmlParser().ParseDocumentAsync(await duplicate.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual("Office", document.QuerySelector("#group-name")!.GetAttribute("value"));
            Assert.AreEqual("Original description", document.QuerySelector("#group-description")!.TextContent);
            Assert.IsNotNull(document.QuerySelector(".device-field-error"));
        }
        string availableDevices = $"/groups/{group.Id:D}?filter=available&serviceSearch=orders&serviceFilter=all&servicePage=2";
        using (HttpResponseMessage available = await client.GetAsync(availableDevices, token))
        {
            var document = await new HtmlParser().ParseDocumentAsync(await available.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(document.QuerySelector($".scope-tabs a[href='{availableDevices}#devices']"));
            Assert.IsNotNull(document.QuerySelector($".scope-tabs a[href='{availableDevices}#services']"));
            string expectedMemberList = $"/groups/{group.Id:D}?serviceSearch=orders&serviceFilter=all&servicePage=2#devices";
            string? cancelHref = document.QuerySelector("#devices .section-title a[href$='#devices']")?.GetAttribute("href");
            Assert.IsNotNull(cancelHref);
            Assert.AreEqual(new Uri(client.BaseAddress!, expectedMemberList), new Uri(client.BaseAddress!, cancelHref));
            var form = FindForm(document, "group-members");
            Assert.IsNotNull(form.QuerySelector($"input[name='deviceIds'][value='{device.Device.Id:D}']"));
            var fields = Hidden(form);
            fields["deviceIds"] = device.Device.Id.ToString("D");
            fields["operation"] = "add";
            using HttpResponseMessage response = await client.PostAsync(availableDevices, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync(token));
            Assert.AreEqual(new Uri(client.BaseAddress!, expectedMemberList), new Uri(client.BaseAddress!, response.Headers.Location!));
        }
        Assert.AreEqual(1, (await groups.GetAsync(group.Id, token))!.DeviceCount);
        Assert.AreEqual(device.Device.Id, (await devices.ListForOverviewAsync(1, token, group.Id)).Items.Single().Id);
        Assert.IsEmpty((await devices.ListForOverviewAsync(1, token, Guid.CreateVersion7())).Items);
        var alternate = (await groups.CreateAsync(new GroupInput("Remote site", ""), actor, token)).Group!;
        using (var monitor = await client.GetAsync($"/groups/{group.Id:D}/monitor", token))
        {
            Assert.AreEqual(HttpStatusCode.OK, monitor.StatusCode);
            var document = await new HtmlParser().ParseDocumentAsync(await monitor.Content.ReadAsStringAsync(token), token);
            Assert.IsNotNull(document.QuerySelector($"main a[href='/events?group={group.Id:D}']"));
            Assert.IsNotNull(document.QuerySelector($"main a[href='/devices/{device.Device.Id:D}?group={group.Id:D}']"));
            Assert.IsNotNull(document.QuerySelector($"a.metric[href='/groups/{group.Id:D}/monitor#overview-ping']"));
            Assert.IsNotNull(document.QuerySelector(".console-links a[href='/settings']"));
            var switchLink = document.QuerySelector($".console-links a[href='/groups/{alternate.Id:D}/monitor']");
            Assert.IsNotNull(switchLink);
            using var switched = await client.GetAsync(switchLink.GetAttribute("href"), token);
            switched.EnsureSuccessStatusCode();
            var other = await new HtmlParser().ParseDocumentAsync(await switched.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual(alternate.Name, other.QuerySelector("main h1")?.TextContent);
            Assert.IsNull(other.QuerySelector($"main a[href*='{device.Device.Id:D}']"));
            await VerifyGroupNavigationAsync(groupWeb, group.Id, group.Name, alternate.Id, device.Device.Id);
            Assert.AreEqual(1, (await groups.GetAsync(alternate.Id, token))!.DeviceCount);
            Assert.AreEqual(1, (await groups.GetAsync(group.Id, token))!.DeviceCount);
        }
        using (var members = await client.GetAsync($"/groups/{group.Id:D}", token))
        {
            var form = FindForm(await new HtmlParser().ParseDocumentAsync(await members.Content.ReadAsStringAsync(token), token), "group-members");
            var fields = Hidden(form);
            fields["deviceIds"] = device.Device.Id.ToString("D");
            fields["operation"] = "remove";
            using var response = await client.PostAsync($"/groups/{group.Id:D}", new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }
        Assert.AreEqual(0, (await groups.GetAsync(group.Id, token))!.DeviceCount);
        var candidate = new ApplicationCandidate(Guid.CreateVersion7(), "orders", "production", "Orders", "", DateTimeOffset.UtcNow);
        var application = new ApplicationService(candidate, DateTimeOffset.UtcNow);
        await using (var db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        {
            db.ApplicationServices.Add(application);
            await db.SaveChangesAsync(token);
        }
        using (var available = await client.GetAsync($"/groups/{group.Id:D}?serviceFilter=available", token))
        {
            var form = FindForm(await new HtmlParser().ParseDocumentAsync(await available.Content.ReadAsStringAsync(token), token), "group-services");
            Assert.IsNotNull(form.QuerySelector($"input[name='serviceIds'][value='{application.Id:D}']"));
            var fields = Hidden(form);
            fields["serviceIds"] = application.Id.ToString("D");
            fields["serviceOperation"] = "add";
            using var response = await client.PostAsync($"/groups/{group.Id:D}?serviceFilter=available", new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }
        Assert.AreEqual(1, (await groups.GetAsync(group.Id, token))!.ServiceCount);
        using (var members = await client.GetAsync($"/groups/{group.Id:D}", token))
        {
            var form = FindForm(await new HtmlParser().ParseDocumentAsync(await members.Content.ReadAsStringAsync(token), token), "group-services");
            var fields = Hidden(form);
            fields["serviceIds"] = application.Id.ToString("D");
            fields["serviceOperation"] = "remove";
            using var response = await client.PostAsync($"/groups/{group.Id:D}", new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }
        Assert.AreEqual(0, (await groups.GetAsync(group.Id, token))!.ServiceCount);
        var createUrl = $"/devices/new?group={group.Id:D}";
        using (var page = await client.GetAsync(createUrl, token))
        {
            var document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            var form = FindForm(document, "device-edit");
            Assert.IsNotNull(form.QuerySelector($"input[name='Input.SelectedGroups'][value='{group.Id:D}'][checked]"));
            var fields = Hidden(form);
            fields["Input.Name"] = "Grouped device";
            fields["Input.Address"] = "grouped.example";
            fields["Input.SelectedGroups"] = group.Id.ToString("D");
            using var saved = await client.PostAsync(createUrl, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            var grouped = (await devices.FindAddressMatchesAsync(["grouped.example"], null, token)).Single();
            Assert.AreEqual(group.Id, (await groups.ListForDeviceAsync(grouped.Id, 1, token)).Items.Single().Id);
        }
        var invalidGroup = new DeviceInput("Missing group", "rejected.example", [], false, GroupEdits: new([Guid.CreateVersion7()], []));
        Assert.AreEqual(DeviceResultStatus.Invalid, (await devices.CreateAsync(invalidGroup, actor, token)).Status);
        Assert.IsEmpty(await devices.FindAddressMatchesAsync(["rejected.example"], null, token));
        string managedGroupUrl = $"/groups/{group.Id:D}?listSearch=Office&listPage=2";
        using (HttpResponseMessage page = await client.GetAsync(managedGroupUrl, token))
        {
            IDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            Assert.AreEqual("/groups?search=Office&page=2", document.QuerySelector("main > a")!.GetAttribute("href"));
            Assert.IsNotNull(document.QuerySelector($"a[href='/groups/{group.Id:D}/edit?listSearch=Office&listPage=2']"));
            Dictionary<string, string> fields = Hidden(FindForm(document, "group-delete"));
            fields["Deletion.Confirm"] = "true";
            using HttpResponseMessage response = await client.PostAsync(managedGroupUrl, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync(token));
            Assert.AreEqual("/groups?search=Office&page=2", new Uri(client.BaseAddress!, response.Headers.Location!).PathAndQuery);
        }
        Assert.IsNull(await groups.GetAsync(group.Id, token));
        await using var selfDb = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
        var self = new Group("Self", DateTimeOffset.UtcNow);
        selfDb.Groups.Add(self);
        await selfDb.SaveChangesAsync(token);
        var selfGroup = await groups.GetAsync(self.Id, token);
        Assert.IsTrue(selfGroup!.IsSelf);
        using var selfPage = await client.GetAsync($"/groups/{self.Id:D}", token);
        selfPage.EnsureSuccessStatusCode();
        var selfDocument = await new HtmlParser().ParseDocumentAsync(await selfPage.Content.ReadAsStringAsync(token), token);
        Assert.IsNull(selfDocument.QuerySelector("input[value='group-delete']"));
        Assert.AreEqual(GroupResultStatus.Protected, (await groups.DeleteAsync(self.Id, selfGroup.Version, actor, token)).Status);
        Assert.AreEqual(GroupResultStatus.Invalid, (await groups.UpdateAsync(self.Id, new("Renamed", null, selfGroup.Version), actor, token)).Status);
        Assert.IsNotNull(await groups.GetAsync(self.Id, token));
    }, context.CancellationToken);

    private static async Task VerifyGroupNavigationAsync(WebApplicationFactory<Program> groupWeb, Guid groupId, string groupName, Guid emptyGroupId, Guid deviceId)
    {
        using var preview = groupWeb.WithWebHostBuilder(builder => builder.UseUrls("http://127.0.0.1:0"));
        preview.UseKestrel(0);
        preview.StartServer();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 960 } });
        var url = new Uri(preview.ClientOptions.BaseAddress, $"/groups/{groupId:D}/monitor").ToString();
        await page.GotoAsync(url);
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = groupName, Exact = true }).WaitForAsync();
        var output = Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR");
        if (!string.IsNullOrEmpty(output))
        {
            Directory.CreateDirectory(output);
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, "group-desktop.png") });
        }
        await page.SetViewportSizeAsync(390, 844);
        Assert.IsTrue(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        if (!string.IsNullOrEmpty(output))
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, "group-mobile.png") });
        var sections = page.Locator(".scope-tabs");
        await sections.GetByRole(AriaRole.Link, new() { Name = "群組設備" }).ClickAsync();
        await page.WaitForURLAsync($"**/groups/{groupId:D}#devices");
        await Assertions.Expect(page.Locator("section#devices h2")).ToBeInViewportAsync();
        await page.GotoAsync(new Uri(preview.ClientOptions.BaseAddress, $"/groups/{groupId:D}?filter=available#devices").ToString());
        foreach (var (label, anchor) in new[] { ("群組服務", "services"), ("群組設備", "devices") })
        {
            await sections.GetByRole(AriaRole.Link, new() { Name = label }).ClickAsync();
            var current = new Uri(page.Url);
            Assert.AreEqual($"/groups/{groupId:D}?filter=available#{anchor}", current.PathAndQuery + current.Fragment);
            await Assertions.Expect(page.Locator($"section#{anchor} h2")).ToBeInViewportAsync();
        }
        await page.GotoAsync(new Uri(preview.ClientOptions.BaseAddress, $"/groups/{emptyGroupId:D}/monitor").ToString());
        await page.GetByRole(AriaRole.Link, new() { Name = "加入設備", Exact = true }).ClickAsync();
        var picker = page.Locator("#devices");
        await picker.GetByRole(AriaRole.Heading, new() { Name = "將設備加入「Remote site」" }).WaitForAsync();
        await picker.GetByRole(AriaRole.Checkbox, new() { Name = "選取 Router" }).CheckAsync();
        await picker.GetByRole(AriaRole.Button, new() { Name = "加入所選設備" }).ClickAsync();
        await page.WaitForURLAsync($"**/groups/{emptyGroupId:D}#devices");
        await Assertions.Expect(picker.GetByRole(AriaRole.Link, new() { Name = "Router", Exact = true })).ToBeVisibleAsync();
        await picker.GetByRole(AriaRole.Link, new() { Name = "加入設備", Exact = true }).ClickAsync();
        await Assertions.Expect(picker.GetByText("目前沒有可加入此群組的設備。")).ToBeVisibleAsync();

        var editUrl = new Uri(preview.ClientOptions.BaseAddress, $"/devices/{deviceId:D}/edit").ToString();
        await page.GotoAsync(editUrl);
        var office = page.GetByRole(AriaRole.Checkbox, new() { Name = groupName, Exact = true });
        var remote = page.GetByRole(AriaRole.Checkbox, new() { Name = "Remote site", Exact = true });
        await Assertions.Expect(office).ToBeCheckedAsync();
        await Assertions.Expect(remote).ToBeCheckedAsync();
        await remote.UncheckAsync();
        await office.UncheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設備" }).ClickAsync();
        await page.WaitForURLAsync($"**/devices/{deviceId:D}");
        await page.GotoAsync(editUrl);
        await Assertions.Expect(office).Not.ToBeCheckedAsync();
        await Assertions.Expect(remote).Not.ToBeCheckedAsync();
        await office.CheckAsync();
        await remote.CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存設備" }).ClickAsync();
        await page.WaitForURLAsync($"**/devices/{deviceId:D}");
        await page.GotoAsync(editUrl);
        await Assertions.Expect(office).ToBeCheckedAsync();
        await Assertions.Expect(remote).ToBeCheckedAsync();
    }

    private static async Task<Dictionary<string, string>> FieldsAsync(HttpResponseMessage response, string name, CancellationToken token) =>
        Hidden(FindForm(await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token), name));

    private static IElement FindForm(IDocument document, string name) => document.QuerySelectorAll("form")
        .Single(form => form.QuerySelector("input[name='_handler']")?.GetAttribute("value") == name);

    private static Dictionary<string, string> Hidden(IElement form) => form.QuerySelectorAll("input[type=hidden][name]")
        .ToDictionary(input => input.GetAttribute("name")!, input => input.GetAttribute("value") ?? "");
    private sealed class UnknownObservation : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<Guid, PublicHealthOverview>()) });
    }

}
