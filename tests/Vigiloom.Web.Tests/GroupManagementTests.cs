extern alias ResourcesHost;
using Vigiloom.Infrastructure.Clients.Overview;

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
using Vigiloom.Contracts.Publishing;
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
        using WebApplicationFactory<Program> groupWeb = web.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient<PublicObservationClient>().ConfigurePrimaryHttpMessageHandler(() => new UnknownObservation())));
        using HttpClient client = groupWeb.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using (HttpResponseMessage loginPage = await client.GetAsync("/account/login", token))
        {
            Dictionary<string, string>? fields = await FieldsAsync(loginPage, "login", token);
            fields["Input.UserName"] = "admin";
            fields["Input.Password"] = "Strong-Password-123";
            using HttpResponseMessage login = await client.PostAsync("/account/login", new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
        }
        Guid actor = Guid.CreateVersion7();
        await using AsyncServiceScope scope = groupWeb.Services.CreateAsyncScope();
        IGroupManagement? groups = scope.ServiceProvider.GetRequiredService<IGroupManagement>();
        IDeviceManagement devices = scope.ServiceProvider.GetRequiredService<IDeviceManagement>();
        GroupResult? created = await groups.CreateAsync(new GroupInput("Office", "Test"), actor, token);
        Assert.AreEqual(GroupResultStatus.Success, created.Status);
        GroupDetails? group = created.Group!;
        DeviceResult device = await devices.CreateAsync(new DeviceInput("Router", "router.example", [], false), actor, token);
        Assert.IsNotNull(device.Device);
        const string createGroup = "/groups?edit=true";
        using (HttpResponseMessage edit = await client.GetAsync(createGroup, token))
        {
            Dictionary<string, string> fields = await FieldsAsync(edit, "group-edit", token);
            fields["Input.Name"] = "Office";
            fields["Input.Description"] = "Original description";
            using HttpResponseMessage duplicate = await client.PostAsync(createGroup, new FormUrlEncodedContent(fields), token);
            IDocument document = await new HtmlParser().ParseDocumentAsync(await duplicate.Content.ReadAsStringAsync(token), token);
            Assert.IsNull(document.QuerySelector("dialog .overlay, dialog .group-table"));
            Assert.AreEqual("/groups", document.QuerySelector("dialog [data-dialog-close]")?.GetAttribute("href"));
            Assert.AreEqual("Office", document.QuerySelector("input[name='Input.Name']")?.GetAttribute("value"));
            Assert.AreEqual("Original description", document.QuerySelector("textarea[name='Input.Description']")?.TextContent.Trim());
            Assert.IsNotNull(document.QuerySelector("[role='alert']"));
        }

        string editor = $"/groups/{group.Id:D}?edit=true";
        using (HttpResponseMessage edit = await client.GetAsync(editor, token))
        {
            Dictionary<string, string> fields = await FieldsAsync(edit, "group-edit", token);
            fields["Input.Name"] = "Office monitoring";
            fields["Input.Description"] = "Monitored assets";
            fields["Input.IsPublic"] = "true";
            using HttpResponseMessage saved = await client.PostAsync(editor, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
        }
        GroupDetails published = (await groups.GetAsync(group.Id, token))!;
        Assert.AreEqual("Office monitoring", published.Name);
        Assert.AreEqual("Monitored assets", published.Description);
        Assert.IsTrue(published.IsPublic);

        await SetMemberAsync(editor + "&members=devices", device.Device.Id, include: true);
        Assert.AreEqual(1, (await groups.GetAsync(group.Id, token))!.DeviceCount);
        Assert.AreEqual(device.Device.Id, (await devices.ListForOverviewAsync(1, token, group.Id)).Items.Single().Id);
        GroupDetails alternate = (await groups.CreateAsync(new GroupInput("Remote site", ""), actor, token)).Group!;
        await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            db.Devices.AddRange(Enumerable.Range(1, GroupLimits.PageSize)
                .Select(i => new Device($"Switch {i:D2}", $"switch-{i}.example", false, now)));
            await db.SaveChangesAsync(token);
        }
        await VerifyGroupNavigationAsync(groupWeb, group.Id, published.Name, alternate.Id, device.Device.Id);
        await SetMemberAsync(editor + "&members=devices&membership=in", device.Device.Id, include: false);
        Assert.AreEqual(0, (await groups.GetAsync(group.Id, token))!.DeviceCount);

        ApplicationCandidate candidate = new(Guid.CreateVersion7(), "orders", "production", "Orders", "", DateTimeOffset.UtcNow);
        ApplicationService application = new(candidate, DateTimeOffset.UtcNow);
        await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
        {
            db.ApplicationServices.Add(application);
            await db.SaveChangesAsync(token);
        }
        string serviceEditor = editor + "&members=services";
        await SetMemberAsync(serviceEditor, application.Id, include: true);
        Assert.AreEqual(1, (await groups.GetAsync(group.Id, token))!.ServiceCount);
        await SetMemberAsync(serviceEditor, application.Id, include: false);
        Assert.AreEqual(0, (await groups.GetAsync(group.Id, token))!.ServiceCount);

        string createDevice = $"/devices?group={group.Id:D}&form=new";
        using (HttpResponseMessage page = await client.GetAsync(createDevice, token))
        {
            IDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
            IElement form = FindForm(document, "device-form");
            Assert.IsNotNull(form.QuerySelector($"input[name='Input.Selected'][value='{group.Id:D}'][checked]"));
            Dictionary<string, string> fields = Hidden(form);
            fields["Input.Name"] = "Grouped device";
            fields["Input.Target"] = "grouped.example";
            fields["Input.Enabled"] = "true";
            fields["Input.Selected"] = group.Id.ToString("D");
            using HttpResponseMessage saved = await client.PostAsync(createDevice, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
            DeviceDetails grouped = (await devices.FindAddressMatchesAsync(["grouped.example"], null, token)).Single();
            Assert.AreEqual(group.Id, (await groups.ListForDeviceAsync(grouped.Id, 1, token)).Items.Single().Id);

            // A missing destination group must roll back both the rename and the publication change.
            DeviceInput move = new("Renamed device", grouped.Address, [], false, Version: grouped.Version,
                GroupEdits: new([Guid.CreateVersion7()], [group.Id]),
                Publication: new(true, PublicationPolicy.BaselineVersion, grouped.Version));
            Assert.AreEqual(DeviceResultStatus.Conflict, (await devices.UpdateAsync(grouped.Id, move, actor, token)).Status);
            await using ResourcesDbContext verify = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
            Device unchanged = await verify.Devices.SingleAsync(item => item.Id == grouped.Id, token);
            Assert.AreEqual(grouped.Name, unchanged.Name);
            Assert.IsFalse(unchanged.IsPublic);
            Assert.IsTrue(await verify.DeviceGroups.AnyAsync(item => item.DeviceId == grouped.Id && item.GroupId == group.Id, token));
        }
        DeviceInput invalidGroup = new("Missing group", "rejected.example", [], false, GroupEdits: new([Guid.CreateVersion7()], []));
        Assert.AreEqual(DeviceResultStatus.Invalid, (await devices.CreateAsync(invalidGroup, actor, token)).Status);
        Assert.IsEmpty(await devices.FindAddressMatchesAsync(["rejected.example"], null, token));

        GroupDetails beforeDeletion = (await groups.GetAsync(group.Id, token))!;
        Assert.AreEqual(GroupResultStatus.Success, (await groups.DeleteAsync(group.Id, beforeDeletion.Version, actor, token)).Status);
        Assert.IsNull(await groups.GetAsync(group.Id, token));

        async Task SetMemberAsync(string address, Guid member, bool include)
        {
            using HttpResponseMessage page = await client.GetAsync(address, token);
            Dictionary<string, string> fields = await FieldsAsync(page, "group-members", token);
            fields["visibleMember"] = member.ToString("D");
            if (include) fields["selected"] = member.ToString("D");
            using HttpResponseMessage saved = await client.PostAsync(address, new FormUrlEncodedContent(fields), token);
            Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
        }

        await using ResourcesDbContext selfDb = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
        Group self = new("Self", DateTimeOffset.UtcNow);
        selfDb.Groups.Add(self);
        await selfDb.SaveChangesAsync(token);
        GroupDetails? selfGroup = await groups.GetAsync(self.Id, token);
        Assert.IsTrue(selfGroup!.IsSelf);
        using HttpResponseMessage selfPage = await client.GetAsync($"/groups/{self.Id:D}", token);
        selfPage.EnsureSuccessStatusCode();
        AngleSharp.Html.Dom.IHtmlDocument selfDocument = await new HtmlParser().ParseDocumentAsync(await selfPage.Content.ReadAsStringAsync(token), token);
        Assert.IsNull(selfDocument.QuerySelector("input[value='group-delete']"));
        Assert.AreEqual(GroupResultStatus.Protected, (await groups.DeleteAsync(self.Id, selfGroup.Version, actor, token)).Status);
        Assert.AreEqual(GroupResultStatus.Invalid, (await groups.UpdateAsync(self.Id, new("Renamed", null, selfGroup.Version), actor, token)).Status);
        Assert.IsNotNull(await groups.GetAsync(self.Id, token));
    }, context.CancellationToken);

    private static async Task VerifyGroupNavigationAsync(WebApplicationFactory<Program> groupWeb, Guid groupId, string groupName, Guid emptyGroupId, Guid deviceId)
    {
        using WebApplicationFactory<Program> preview = groupWeb.WithWebHostBuilder(builder => builder.UseUrls("http://127.0.0.1:0"));
        preview.UseKestrel(0);
        preview.StartServer();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync();
        IPage page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 960 } });
        string destination = $"/workspace?group={groupId:D}";
        await page.GotoAsync(new Uri(preview.ClientOptions.BaseAddress,
            "/account/login?ReturnUrl=" + Uri.EscapeDataString(destination)).ToString());
        await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("admin");
        await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Strong-Password-123");
        await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
        ILocator filter = page.Locator(".group-filter");
        await Assertions.Expect(filter.Locator("summary")).ToHaveTextAsync(groupName);
        await page.SetViewportSizeAsync(390, 844);
        Assert.IsTrue(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        await filter.Locator("summary").ClickAsync();
        await filter.GetByRole(AriaRole.Link, new() { Name = "Remote site", Exact = true }).ClickAsync();
        await Assertions.Expect(filter.Locator("summary")).ToHaveTextAsync("Remote site");
        Assert.Contains($"group={emptyGroupId:D}", new Uri(page.Url).Query);

        string editUrl = new Uri(preview.ClientOptions.BaseAddress, $"/devices/{deviceId:D}?edit=true").ToString();
        await page.GotoAsync(editUrl);
        ILocator office = page.GetByRole(AriaRole.Checkbox, new() { Name = groupName, Exact = true });
        await Assertions.Expect(office).ToBeCheckedAsync();
        await office.UncheckAsync();
        await SaveDeviceAsync();
        await page.GetByRole(AriaRole.Dialog).WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await page.GotoAsync(editUrl);
        await Assertions.Expect(office).Not.ToBeCheckedAsync();
        await office.CheckAsync();
        await SaveDeviceAsync();
        await page.GetByRole(AriaRole.Dialog).WaitForAsync(new() { State = WaitForSelectorState.Detached });

        string groupUrl = new Uri(preview.ClientOptions.BaseAddress, $"/groups/{groupId:D}?edit=true").ToString();
        await page.GotoAsync(groupUrl);
        ILocator description = page.Locator("textarea[name='Input.Description']");
        ILocator visibility = page.GetByLabel("公開群組", new() { Exact = true });
        await description.FillAsync("Changed from group editor");
        ILocator devicesTab = page.GetByRole(AriaRole.Link, new() { Name = "設備成員" });
        await devicesTab.ClickAsync();
        await Assertions.Expect(page.Locator("[data-unsaved]")).ToBeVisibleAsync();
        await visibility.UncheckAsync();
        IResponse saved = await page.RunAndWaitForResponseAsync(
            () => page.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync(),
            response => response.Request.Method == "POST" && response.Url == groupUrl);
        Assert.AreEqual(302, saved.Status);
        await page.WaitForURLAsync("**/groups");
        await page.GotoAsync(groupUrl);
        await Assertions.Expect(description).ToHaveValueAsync("Changed from group editor");
        await Assertions.Expect(visibility).Not.ToBeCheckedAsync();

        await devicesTab.ClickAsync();
        ILocator member = page.GetByRole(AriaRole.Checkbox, new() { Name = "Router" });
        await Assertions.Expect(member).ToBeCheckedAsync();
        await member.UncheckAsync();
        ILocator next = page.GetByRole(AriaRole.Link, new() { Name = "下一頁", Exact = true });
        await next.ClickAsync();
        await Assertions.Expect(page.Locator("[data-unsaved]")).ToBeVisibleAsync();
        await Assertions.Expect(member).Not.ToBeCheckedAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "應用服務成員" }).ClickAsync();
        await Assertions.Expect(page.Locator("[data-unsaved]")).ToBeVisibleAsync();
        await Assertions.Expect(member).Not.ToBeCheckedAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "還原修改" }).ClickAsync();
        await Assertions.Expect(member).ToBeCheckedAsync();
        await next.ClickAsync();
        await Assertions.Expect(page.Locator(".group-members .check")).ToHaveCountAsync(1);
        await page.GetByRole(AriaRole.Searchbox, new() { Name = "搜尋成員" }).FillAsync("router.example");
        await page.Locator("[name=membership]").SelectOptionAsync("in");
        await page.GetByRole(AriaRole.Button, new() { Name = "篩選", Exact = true }).ClickAsync();
        await page.WaitForURLAsync("**membership=in*");
        await member.UncheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存成員" }).ClickAsync();
        await Assertions.Expect(page.GetByText("沒有符合條件的成員")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "清除", Exact = true }).ClickAsync();
        await member.CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "儲存成員" }).ClickAsync();
        await Assertions.Expect(devicesTab).ToContainTextAsync("1");
        Assert.IsTrue(await page.Locator(".group-editor").EvaluateAsync<bool>("e => e.scrollWidth <= e.clientWidth"));
        if (Environment.GetEnvironmentVariable("VIGILOOM_WORKSPACE_UI_EVIDENCE_DIR") is { Length: > 0 } evidence)
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "groups-mobile.png") });

        async Task SaveDeviceAsync()
        {
            IResponse result = await page.RunAndWaitForResponseAsync(
                () => page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync(),
                response => response.Request.Method == "POST" && response.Url == editUrl);
            Assert.AreEqual(302, result.Status);
        }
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
