extern alias GatewayHost;
extern alias IdentityHost;
extern alias ResourcesHost;
extern alias HostMonitoring;
using Vigiloom.Infrastructure.Clients.Network;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Network;
using Vigiloom.Infrastructure.Authentication;
using ResourcesHost::Vigiloom.Resources.Application.AgentIdentity;
using IdentityHost::Vigiloom.Identity.Application;
using IdentityHost::Vigiloom.Identity.Domain;
using IdentityHost::Vigiloom.Identity.Persistence;
using ResourcesHost::Vigiloom.Resources.Persistence;
using AgentVersionAssignment = ResourcesHost::Vigiloom.Resources.Domain.AgentVersionAssignment;
using HostMonitoring::Vigiloom.HostMonitoring.Persistence;
using ResourcesHost::Vigiloom.Resources.AgentPackages;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RemoteIdentityHttpTestsGateway(TestContext context)
{
    [TestMethod]
    public Task GatewayUsesRealIdentityAndResourcesForAuthorization() =>
        ExecuteGatewayScenarioAsync(false);

    [TestMethod]
    [TestCategory("Browser")]
    public Task GatewayAllowsAgentVersionAssignment() =>
        ExecuteGatewayScenarioAsync(true);

    private Task ExecuteGatewayScenarioAsync(bool verifyBrowser) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (webDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (identityDb, innerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourceDb, resourceToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (hostDb, token) =>
        {
            EphemeralDataProtectionProvider keys = new();
            using WebApplicationFactory<IdentityHost::Program> identity = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:VigiloomIdentity"] = identityDb.ConnectionString }));
            });
            identity.UseKestrel(0);
            identity.StartServer();
            string identityAddress = Address(identity.Services);
            IDbContextFactory<IdentityAccessDbContext> identityFactory = identity.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            await using (IdentityAccessDbContext db = await identityFactory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await RoleInitializer.InitializeAsync(identityFactory, token);
            await using AsyncServiceScope identityScope = identity.Services.CreateAsyncScope();
            UserManager<Account> users = identityScope.ServiceProvider.GetRequiredService<UserManager<Account>>();
            Account reader = new() { UserName = "gateway-reader" };
            Account admin = new() { UserName = "gateway-admin" };
            Account twoFactorAdmin = new() { UserName = "gateway-agent-2fa" };
            Assert.IsTrue((await users.CreateAsync(reader, "Reader-Password-123")).Succeeded);
            Assert.IsTrue((await users.AddToRoleAsync(reader, BuiltInRoles.ReadOnly)).Succeeded);
            Assert.IsTrue((await users.CreateAsync(admin, "Admin-Password-123")).Succeeded);
            Assert.IsTrue((await users.AddToRoleAsync(admin, BuiltInRoles.Administrator)).Succeeded);
            Assert.IsTrue((await users.CreateAsync(twoFactorAdmin, "Agent-Password-123")).Succeeded);
            Assert.IsTrue((await users.AddToRoleAsync(twoFactorAdmin, BuiltInRoles.Administrator)).Succeeded);
            Assert.IsTrue((await users.ResetAuthenticatorKeyAsync(twoFactorAdmin)).Succeeded);
            string? authenticatorKey = await users.GetAuthenticatorKeyAsync(twoFactorAdmin);
            Assert.IsNotNull(authenticatorKey);
            Assert.IsTrue((await users.SetTwoFactorEnabledAsync(twoFactorAdmin, true)).Succeeded);
            byte[] secret = RandomNumberGenerator.GetBytes(32);
            ApiCredential credential = new("gateway", SHA256.HashData(secret), true, DateTimeOffset.UtcNow.AddDays(1), admin.Id);
            await using (IdentityAccessDbContext db = await identityFactory.CreateDbContextAsync(token)) { db.ApiCredentials.Add(credential); await db.SaveChangesAsync(token); }

            string installerCache = Path.Combine(Path.GetTempPath(), "vigiloom-installer-route-" + Guid.CreateVersion7().ToString("N"));
            using WebApplicationFactory<ResourcesHost::Program> resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Resources"] = resourceDb.ConnectionString, ["Services:Identity:Url"] = identityAddress, ["Vigiloom:AgentPackages:CachePath"] = installerCache,
                  ["Vigiloom:Gateway:TrustedProxies:0"] = "127.0.0.1" }));
                builder.ConfigureTestServices(services =>
                {
                    ServiceDescriptor? dispatcher = services.SingleOrDefault(item => item.ImplementationType?.Name == "WorkDispatcher");
                    if (dispatcher is not null) services.Remove(dispatcher);
                    services.RemoveAll<IDataProtectionProvider>();
                    services.AddSingleton<IDataProtectionProvider>(keys);
                    services.RemoveAll<IPackageLibraryTransport>();
                    services.AddSingleton<IPackageLibraryTransport, Vigiloom.Tests.Fixtures.AvailablePackageTransport>();
                });
            });
            resources.UseKestrel(0);
            resources.StartServer();
            string resourcesAddress = Address(resources.Services);
            await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> scheduleOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(resourceDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduleOptions)) await db.Database.MigrateAsync(token);

            DbContextOptions<HostMonitoringDbContext> hostOptions = new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(hostDb.ConnectionString,
                sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            await using (HostMonitoringDbContext db = new(hostOptions)) await db.Database.MigrateAsync(token);
            using WebApplicationFactory<HostMonitoring::Program> host = new WebApplicationFactory<HostMonitoring::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.UseSetting("ConnectionStrings:HostMonitoring", hostDb.ConnectionString);
                builder.UseSetting("Services:Resources:Url", resourcesAddress);
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.UseSetting("RabbitMQ:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDataProtectionProvider>();
                    services.AddSingleton<IDataProtectionProvider>(keys);
                    services.AddHttpClient("HostSession").ConfigurePrimaryHttpMessageHandler(() => new EsxiHandler());
                });
            });
            host.UseKestrel(0);
            host.StartServer();
            string hostAddress = Address(host.Services);
            resources.Services.GetRequiredService<IConfiguration>()["Services:Host:Url"] = hostAddress;

            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseUrls("http://127.0.0.1:0");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Vigiloom"] = webDb.ConnectionString, ["Hangfire:Enabled"] = "false", ["Services:Identity:Url"] = identityAddress, ["Services:Resources:Url"] = resourcesAddress,
                  ["Services:HostMonitoring:Url"] = hostAddress, ["Services:Operations:Url"] = "http://127.0.0.1:1",
                  ["Services:Network:Url"] = "http://127.0.0.1:1", ["Services:Security:Url"] = "http://127.0.0.1:1" }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDataProtectionProvider>();
                    services.AddSingleton<IDataProtectionProvider>(keys);
                    services.AddHttpClient("security").ConfigurePrimaryHttpMessageHandler(() => new MonitoringTestHandler());
                    services.AddHttpClient<RemotePingStatusReader>().ConfigurePrimaryHttpMessageHandler(() => new MonitoringTestHandler());
                });
            });
            web.UseKestrel(0);
            web.StartServer();
            using WebApplicationFactory<GatewayHost::Program> gateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ReverseProxy:Clusters:web:Destinations:web:Address"] = Address(web.Services), ["Services:Identity:Url"] = identityAddress,
                  ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = resourcesAddress,
                  ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = hostAddress,
                  ["Vigiloom:Gateway:AgentIdentityAddress"] = hostAddress }));
                builder.ConfigureTestServices(services => { services.RemoveAll<IDataProtectionProvider>(); services.AddSingleton<IDataProtectionProvider>(keys); });
            });
            WebApplicationFactoryClientOptions options = new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false };
            using HttpClient anonymous = gateway.CreateClient(options);
            using (HttpResponseMessage denied = await anonymous.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (HttpResponseMessage denied = await anonymous.GetAsync("/api/v1/groups/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
            AgentInstallationRequest install = new("gateway-admin", "Admin-Password-123", null, "automatic agent", "127.0.0.1", Guid.CreateVersion7(), RandomNumberGenerator.GetBytes(32));
            using (HttpResponseMessage denied = await anonymous.PostAsJsonAsync("/api/v1/agent/install", install with { UserName = "gateway-reader", Password = "Reader-Password-123" }, token))
                Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage accepted = await anonymous.PostAsJsonAsync("/api/v1/agent/install", install, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                AgentInstallationResponse? installation = await accepted.Content.ReadFromJsonAsync<AgentInstallationResponse>(cancellationToken: token);
                Assert.IsNotNull(installation);
                await using ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
                Assert.IsTrue(await db.Devices.AnyAsync(device => device.Id == installation.DeviceId && device.DeepMonitoring, token));
            }
            AgentInstallationRequest twoFactorInstall = install with { UserName = "gateway-agent-2fa", Password = "Agent-Password-123", Name = "two-factor agent", InstallationId = Guid.CreateVersion7(), EnrollmentSecret = RandomNumberGenerator.GetBytes(32) };
            using (HttpResponseMessage challenge = await anonymous.PostAsJsonAsync("/api/v1/agent/install", twoFactorInstall, token))
                Assert.AreEqual(HttpStatusCode.Unauthorized, challenge.StatusCode);
            string code = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(authenticatorKey)).ComputeTotp();
            using (HttpResponseMessage accepted = await anonymous.PostAsJsonAsync("/api/v1/agent/install", twoFactorInstall with { TwoFactorCode = code }, token))
                Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
            using HttpClient readClient = gateway.CreateClient(options);
            string readerCookie = await LoginAsync(readClient, "gateway-reader", "Reader-Password-123", token);
            using (HttpResponseMessage read = await readClient.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
            using (HttpResponseMessage groups = await readClient.GetAsync("/api/v1/groups/", token)) Assert.AreEqual(HttpStatusCode.OK, groups.StatusCode);
            using (HttpResponseMessage denied = await readClient.PostAsJsonAsync("/api/v1/groups/", new GroupInput("denied", null), token)) Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            using (HttpResponseMessage packages = await readClient.GetAsync("/api/v1/agent-packages", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, packages.StatusCode);
                Assert.IsTrue(packages.Headers.CacheControl?.NoStore);
            }
            using (HttpResponseMessage invalidPage = await readClient.GetAsync("/api/v1/agent-packages?page=0", token)) Assert.AreEqual(HttpStatusCode.BadRequest, invalidPage.StatusCode);
            using (HttpResponseMessage deniedAgent = await readClient.GetAsync("/api/v1/agent/identity", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, deniedAgent.StatusCode);
            using (HttpResponseMessage deniedManagement = await readClient.GetAsync($"/api/v1/agent-management/devices/{Guid.CreateVersion7():D}", token)) Assert.AreEqual(HttpStatusCode.Forbidden, deniedManagement.StatusCode);
            using WebApplicationFactory<Program> secondWeb = web.WithWebHostBuilder(_ => { });
            secondWeb.UseKestrel(0);
            secondWeb.StartServer();
            using WebApplicationFactory<GatewayHost::Program> secondGateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ReverseProxy:Clusters:web:Destinations:web:Address"] = Address(secondWeb.Services), ["Services:Identity:Url"] = identityAddress,
                  ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = resourcesAddress }));
                builder.ConfigureTestServices(services => { services.RemoveAll<IDataProtectionProvider>(); services.AddSingleton<IDataProtectionProvider>(keys); });
            });
            using HttpClient secondInstance = secondGateway.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = options.BaseAddress, AllowAutoRedirect = false, HandleCookies = false });
            secondInstance.DefaultRequestHeaders.Add("Cookie", readerCookie);
            using (HttpResponseMessage read = await secondInstance.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
            using (HttpResponseMessage forbidden = await readClient.PostAsJsonAsync("/api/v1/devices/", new DeviceInput("denied", "example.org", [], false), token)) Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using HttpClient adminClient = gateway.CreateClient(options);
            await LoginAsync(adminClient, "gateway-admin", "Admin-Password-123", token);
            string installPage = await adminClient.GetStringAsync("/devices/agent-install", token);
            AngleSharp.Html.Dom.IHtmlDocument installDocument = await new HtmlParser().ParseDocumentAsync(installPage, token);
            Assert.Contains("安裝 Agent", installDocument.QuerySelector("h1")?.TextContent ?? "");
            Assert.IsNotNull(installDocument.QuerySelector("a[href='/settings/agent-packages']"));
            string installerDirectory = Path.Combine(installerCache, "installers");
            Directory.CreateDirectory(installerDirectory);
            try
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes("offline installer");
                string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                string path = Path.Combine(installerDirectory, "1.2.3-vigiloom-agent-win-x64.zip");
                await File.WriteAllBytesAsync(path, bytes, token);
                await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(new AgentReleaseAsset("win-x64", bytes.Length, hash)), token);
                using HttpResponseMessage denied = await readClient.GetAsync("/api/v1/agent-installers/1.2.3/win-x64", token);
                Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
                using HttpResponseMessage download = await adminClient.GetAsync("/api/v1/agent-installers/1.2.3/win-x64", token);
                Assert.AreEqual(HttpStatusCode.OK, download.StatusCode);
                Assert.AreSequenceEqual(bytes, await download.Content.ReadAsByteArrayAsync(token));
            }
            finally { Directory.Delete(installerCache, recursive: true); }
            using (HttpResponseMessage missingDevice = await adminClient.GetAsync($"/api/v1/agent-management/devices/{Guid.CreateVersion7():D}", token)) Assert.AreEqual(HttpStatusCode.NotFound, missingDevice.StatusCode);
            using (HttpResponseMessage anti = await adminClient.GetAsync("/api/v1/session/antiforgery", token))
            {
                using JsonDocument json = JsonDocument.Parse(await anti.Content.ReadAsStringAsync(token));
                adminClient.DefaultRequestHeaders.Add("RequestVerificationToken", json.RootElement.GetProperty("requestToken").GetString());
            }
            using (HttpResponseMessage missingAgent = await adminClient.PostAsync($"/api/v1/agent-management/agents/{Guid.CreateVersion7():D}/revoke", null, token))
                Assert.AreEqual(HttpStatusCode.NotFound, missingAgent.StatusCode);
            using (HttpResponseMessage created = await adminClient.PostAsJsonAsync("/api/v1/devices/", new DeviceInput("gateway device", "example.org", [], false), token)) Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            using (HttpResponseMessage created = await adminClient.PostAsJsonAsync("/api/v1/groups/", new GroupInput("gateway group", null), token)) Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            using HttpResponseMessage createdHost = await adminClient.PostAsJsonAsync("/api/v1/devices/", new DeviceInput("gateway host", "host.example", [], true), token);
            Assert.AreEqual(HttpStatusCode.Created, createdHost.StatusCode);
            DeviceDetails? hostDevice = await createdHost.Content.ReadFromJsonAsync<DeviceDetails>(cancellationToken: token);
            Assert.IsNotNull(hostDevice);
            await using AsyncServiceScope resourcesScope = resources.Services.CreateAsyncScope();
            AgentRegistration registrations = resourcesScope.ServiceProvider.GetRequiredService<AgentRegistration>();
            AgentEnrollmentIssue issued = await registrations.IssueAsync(hostDevice.Id, admin.Id, token);
            Assert.AreEqual(AgentRegistrationStatus.Success, issued.Status);
            byte[] machineSecret = RandomNumberGenerator.GetBytes(32);
            using HttpResponseMessage enrolled = await anonymous.PostAsJsonAsync("/api/v1/agent/enroll", new { EnrollmentSecret = issued.Secret, MachineVerifier = SHA256.HashData(machineSecret) }, token);
            Assert.AreEqual(HttpStatusCode.OK, enrolled.StatusCode);
            using JsonDocument enrollmentJson = JsonDocument.Parse(await enrolled.Content.ReadAsStringAsync(token));
            Guid agentId = enrollmentJson.RootElement.GetProperty("agentId").GetGuid();
            if (verifyBrowser)
            {
                Guid packageId = Guid.CreateVersion7();
                await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                {
                    db.AgentPackages.Add(new ResourcesHost::Vigiloom.Resources.Domain.AgentPackage
                    {
                        Id = packageId, Version = "1.2.3", RuntimeIdentifier = "win-x64", Size = 1,
                        Sha256 = new string('a', 64), ManifestSha256 = new string('b', 64)
                    });
                    await db.SaveChangesAsync(token);
                }
                using (WebApplicationFactory<GatewayHost::Program> browserGateway = new WebApplicationFactory<GatewayHost::Program>().WithWebHostBuilder(builder =>
                {
                    builder.UseUrls("http://127.0.0.1:0");
                    builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ReverseProxy:Clusters:web:Destinations:web:Address"] = Address(web.Services),
                        ["ReverseProxy:Clusters:resources:Destinations:resources:Address"] = resourcesAddress,
                        ["ReverseProxy:Clusters:host-monitoring:Destinations:host-monitoring:Address"] = hostAddress,
                        ["Services:Identity:Url"] = identityAddress
                    }));
                    builder.ConfigureTestServices(services => { services.RemoveAll<IDataProtectionProvider>(); services.AddSingleton<IDataProtectionProvider>(keys); });
                }))
                {
                    browserGateway.UseKestrel(0);
                    browserGateway.StartServer();
                    using IPlaywright playwright = await Playwright.CreateAsync();
                    await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
                    IPage page = await browser.NewPageAsync();
                    await page.GotoAsync(Address(browserGateway.Services) + $"/devices/{hostDevice.Id:D}/agent-version");
                    await page.GetByLabel("帳號", new() { Exact = true }).FillAsync("gateway-admin");
                    await page.GetByLabel("密碼", new() { Exact = true }).FillAsync("Admin-Password-123");
                    await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
                    string assignmentUrl = Address(browserGateway.Services) + $"/devices/{hostDevice.Id:D}/agent-version";
                    await page.Locator("select[name='Input.Package']").SelectOptionAsync(packageId.ToString("D"));
                    await page.GetByRole(AriaRole.Button, new() { Name = "確認版本", Exact = true }).ClickAsync();
                    await page.WaitForURLAsync($"**/devices/{hostDevice.Id:D}?tab=agent");
                    await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        AgentVersionAssignment assignment = await db.AgentVersionAssignments.SingleAsync(x => x.AgentId == agentId, token);
                        Assert.AreEqual(packageId, assignment.PackageId);
                        Assert.IsNotNull(assignment.UpdateId);
                    }
                    await page.GotoAsync(assignmentUrl);
                    await page.Locator("select[name='Input.Package']").SelectOptionAsync("");
                    await page.GetByRole(AriaRole.Button, new() { Name = "確認版本", Exact = true }).ClickAsync();
                    await page.WaitForURLAsync($"**/devices/{hostDevice.Id:D}?tab=agent");
                    await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        AgentVersionAssignment assignment = await db.AgentVersionAssignments.SingleAsync(x => x.AgentId == agentId, token);
                        Assert.IsNull(assignment.PackageId);
                        Assert.IsNull(assignment.UpdateId);
                    }
                    string? cachedInstaller = Path.Combine(installerCache, "installers", "1.2.3-vigiloom-agent-win-x64.zip");
                    Directory.CreateDirectory(Path.GetDirectoryName(cachedInstaller)!);
                    try
                    {
                        byte[] payload = System.Text.Encoding.UTF8.GetBytes("installer");
                        await File.WriteAllBytesAsync(cachedInstaller, payload, token);
                        await File.WriteAllTextAsync(cachedInstaller + ".json", JsonSerializer.Serialize(new AgentReleaseAsset("win-x64", payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)))), token);
                        await page.GotoAsync(Address(browserGateway.Services) + "/devices/agent-install");
                        await page.GetByRole(AriaRole.Heading, new() { Name = "安裝 Agent" }).WaitForAsync();
                        ILocator installer = page.GetByRole(AriaRole.Link, new() { Name = "下載 1.2.3 · 標準版", Exact = true });
                        await Assertions.Expect(installer).ToHaveAttributeAsync("href", "/api/v1/agent-installers/1.2.3/win-x64");
                        ILocator edition = page.GetByRole(AriaRole.Combobox, new() { Name = "CPU 相容性", Exact = true });
                        await edition.SelectOptionAsync("compat");
                        await Assertions.Expect(installer).ToBeHiddenAsync();
                        await edition.SelectOptionAsync("standard");
                        await Assertions.Expect(installer).ToBeVisibleAsync();
                        await page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
                        await page.GetByRole(AriaRole.Button, new() { Name = "複製安裝指令", Exact = true }).ClickAsync();
                        await Assertions.Expect(page.Locator("[data-copy-feedback]")).ToHaveTextAsync("已複製");
                        string copied = await page.EvaluateAsync<string>("navigator.clipboard.readText()");
                        Assert.AreEqual("powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\\install.ps1", copied);
                        if (Environment.GetEnvironmentVariable("VIGILOOM_AGENT_UI_SCREENSHOT") is { Length: > 0 } screenshot)
                            await page.ScreenshotAsync(new() { Path = screenshot, FullPage = true });
                        await VerifyInstallCopyFallbackAsync(page, Address(browserGateway.Services));
                        await page.GotoAsync(Address(browserGateway.Services) + "/devices");
                        await page.GetByRole(AriaRole.Link, new() { Name = "新增設備", Exact = true }).ClickAsync();
                        ILocator editor = page.GetByRole(AriaRole.Dialog, new() { Name = "新增設備", Exact = true });
                        await Assertions.Expect(editor.Locator(".esxi-login")).ToBeHiddenAsync();
                        await editor.GetByLabel("設備名稱", new() { Exact = true }).FillAsync("Device created in dialog");
                        await editor.GetByLabel("主要目標", new() { Exact = true }).FillAsync("figma-preview.example");
                        await editor.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
                        await Assertions.Expect(page.GetByRole(AriaRole.Cell, new() { Name = "Device created in dialog", Exact = true })).ToBeVisibleAsync();
                        await page.GetByRole(AriaRole.Link, new() { Name = "新增設備", Exact = true }).ClickAsync();
                        await editor.GetByLabel("VMware ESXi").CheckAsync();
                        await editor.GetByLabel("設備名稱", new() { Exact = true }).FillAsync("ESXi test");
                        await editor.GetByLabel("主要目標", new() { Exact = true }).FillAsync("esx.example.org");
                        await editor.GetByLabel("ESXi 帳號", new() { Exact = true }).FillAsync("readonly");
                        await editor.GetByLabel("ESXi 密碼", new() { Exact = true }).FillAsync("test-only-key");
                        await editor.GetByRole(AriaRole.Button, new() { Name = "測試連線" }).ClickAsync();
                        await Assertions.Expect(editor.Locator("output")).ToHaveTextAsync("已連線");
                        await editor.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
                        ILocator row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "ESXi test" });
                        await Assertions.Expect(row).ToContainTextAsync("VMware ESXi");
                        await row.GetByRole(AriaRole.Link, new() { Name = "查看", Exact = true }).ClickAsync();
                        await Assertions.Expect(page.Locator(".host-workspace")).ToContainTextAsync("ESXi API");
                        await page.GetByRole(AriaRole.Link, new() { Name = "編輯設備" }).ClickAsync();
                        await Assertions.Expect(page.Locator(".esxi-login")).ToBeVisibleAsync();
                        Assert.DoesNotContain("test-only-key", await page.ContentAsync());
                        await page.Locator("#device-name").FillAsync("ESXi renamed");
                        await page.GetByRole(AriaRole.Button, new() { Name = "儲存", Exact = true }).ClickAsync();
                        await Assertions.Expect(page.Locator(".host-workspace h1")).ToContainTextAsync("ESXi renamed");
                    }
                    finally { Directory.Delete(installerCache, recursive: true); }
                }
            }
            Assert.IsTrue(AgentCredentials.TryDecode(issued.Secret, "vle", out Guid enrollmentId, out byte[]? enrollmentSecret));
            CryptographicOperations.ZeroMemory(enrollmentSecret);
            anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AgentCredentials.Encode("vlr", enrollmentId, machineSecret));
            using (HttpResponseMessage recovered = await anonymous.PostAsJsonAsync("/api/v1/agent/recover", new { EnrollmentSecret = issued.Secret }, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
                using JsonDocument recoveredJson = JsonDocument.Parse(await recovered.Content.ReadAsStringAsync(token));
                Assert.AreEqual(agentId, recoveredJson.RootElement.GetProperty("agentId").GetGuid());
            }
            string oldCredential = AgentCredentials.Encode("vla", agentId, machineSecret);
            byte[] replacementSecret = RandomNumberGenerator.GetBytes(32);
            anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.Secret);
            using (HttpResponseMessage deniedEnrollment = await anonymous.GetAsync("/api/v1/agent/identity", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, deniedEnrollment.StatusCode);
            anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldCredential);
            using (HttpResponseMessage rotated = await anonymous.PostAsJsonAsync("/api/v1/agent/rotation/start", new { MachineVerifier = SHA256.HashData(replacementSecret) }, token)) Assert.AreEqual(HttpStatusCode.NoContent, rotated.StatusCode);
            string replacementCredential = AgentCredentials.Encode("vla", agentId, replacementSecret);
            anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", replacementCredential);
            using (HttpResponseMessage pending = await anonymous.GetAsync("/api/v1/agent/identity", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, pending.StatusCode);
            using (HttpResponseMessage confirmed = await anonymous.PostAsync("/api/v1/agent/rotation/finish", null, token)) Assert.AreEqual(HttpStatusCode.NoContent, confirmed.StatusCode);
            using (HttpResponseMessage confirmedIdentity = await anonymous.GetAsync("/api/v1/agent/identity", token))
            {
                Assert.AreEqual(HttpStatusCode.OK, confirmedIdentity.StatusCode);
                AgentIdentityResponse? agentIdentity = await confirmedIdentity.Content.ReadFromJsonAsync<AgentIdentityResponse>(cancellationToken: token);
                Assert.AreEqual(agentId, agentIdentity!.AgentId);
                Assert.AreEqual(hostDevice.Id, agentIdentity.DeviceId);
            }
            Assert.IsNull(await registrations.AuthenticateAsync(oldCredential, token));
            Assert.IsNotNull(await registrations.AuthenticateAsync(replacementCredential, token));
            Assert.AreEqual(AgentRegistrationStatus.Success, await registrations.RevokeAsync(agentId, admin.Id, token));
            using (HttpResponseMessage revokedAgent = await anonymous.GetAsync("/api/v1/agent/identity", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, revokedAgent.StatusCode);
            await using (ResourcesDbContext db = await resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                Assert.IsTrue(await db.Devices.AnyAsync(device => device.Name == "gateway device", token));
            await using (Microsoft.Data.SqlClient.SqlConnection connection = new(webDb.ConnectionString))
            {
                await connection.OpenAsync(token);
                await using Microsoft.Data.SqlClient.SqlCommand command = connection.CreateCommand();
                command.CommandText = "SELECT OBJECT_ID(N'[resources].[Devices]', N'U')";
                Assert.AreEqual(DBNull.Value, await command.ExecuteScalarAsync(token));
            }
            using HttpClient api = gateway.CreateClient(options);
            api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"vlg_{credential.Id:D}.{WebEncoders.Base64UrlEncode(secret)}");
            using (HttpResponseMessage deniedAgent = await api.GetAsync("/api/v1/agent/identity", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, deniedAgent.StatusCode);
            using (HttpResponseMessage valid = await api.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.OK, valid.StatusCode);
            using (HttpResponseMessage groups = await api.GetAsync("/api/v1/groups/", token)) Assert.AreEqual(HttpStatusCode.OK, groups.StatusCode);
            using (HttpResponseMessage packages = await api.GetAsync("/api/v1/agent-packages", token)) Assert.AreEqual(HttpStatusCode.OK, packages.StatusCode);
            using (HttpResponseMessage deniedManagement = await api.GetAsync($"/api/v1/agent-management/devices/{Guid.CreateVersion7():D}", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, deniedManagement.StatusCode);
            await using (IdentityAccessDbContext db = await identityFactory.CreateDbContextAsync(token))
            { ApiCredential stored = await db.ApiCredentials.SingleAsync(x => x.Id == credential.Id, token); stored.Revoke(DateTimeOffset.UtcNow); await db.SaveChangesAsync(token); }
            using (HttpResponseMessage revoked = await api.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            Assert.IsTrue((await users.UpdateSecurityStampAsync(reader)).Succeeded);
            using (HttpResponseMessage revoked = await readClient.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            using (HttpResponseMessage revoked = await secondInstance.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
        }, resourceToken), innerToken), outerToken), context.CancellationToken);

    private static string Address(IServiceProvider services) => services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    private static async Task<string> LoginAsync(HttpClient client, string username, string password, CancellationToken token)
    {
        using HttpResponseMessage page = await client.GetAsync("/account/login", token);
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(token), token);
        AngleSharp.Dom.IElement form = document.QuerySelectorAll("form").Single(element => element.QuerySelector("input[name='_handler']")?.GetAttribute("value") == "login");
        Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
        fields["Input.UserName"] = username; fields["Input.Password"] = password;
        using HttpResponseMessage login = await client.PostAsync("/account/login", new FormUrlEncodedContent(fields), token);
        Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
        return string.Join("; ", login.Headers.GetValues("Set-Cookie").Select(value => value.Split(';', 2)[0]));
    }
    private static async Task VerifyInstallCopyFallbackAsync(IPage page, string gateway)
    {
        await page.GotoAsync(gateway + "/devices/agent-install?platform=Linux");
        ILocator copy = page.GetByRole(AriaRole.Button, new() { Name = "複製安裝指令", Exact = true });
        ILocator feedback = page.Locator("[data-copy-feedback]");
        const string command = "sudo bash ./install.sh";
        // Loopback exposes the Clipboard API even over HTTP. Simulate a plain HTTP LAN origin.
        await page.EvaluateAsync("() => { Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true }); }");
        await copy.ClickAsync();
        await Assertions.Expect(feedback).ToHaveTextAsync("已複製");
        await page.EvaluateAsync("delete navigator.clipboard");
        Assert.AreEqual(command, await page.EvaluateAsync<string>("navigator.clipboard.readText()"));

        await page.EvaluateAsync("""
            () => {
                Object.defineProperty(navigator, 'clipboard', { value: { writeText: async () => { throw new DOMException('Denied', 'NotAllowedError'); } } });
                document.execCommand = () => false;
            }
            """);
        await copy.ClickAsync();
        await Assertions.Expect(feedback).ToHaveTextAsync("請手動複製指令");
        Assert.AreEqual(command, await page.EvaluateAsync<string>("window.getSelection().toString()"));
    }

    private sealed class EsxiHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("https://esx.example.org/sdk", request.RequestUri?.AbsoluteUri);
            System.Xml.Linq.XElement call = System.Xml.Linq.XElement.Parse(await request.Content!.ReadAsStringAsync(token))
                .Elements().Last().Elements().Single();
            string method = call.Name.LocalName;
            string result = method switch
            {
                "RetrieveServiceContent" => "<returnval><about><apiType>HostAgent</apiType></about><sessionManager type='SessionManager'>session</sessionManager><viewManager type='ViewManager'>view</viewManager><rootFolder type='Folder'>root</rootFolder><propertyCollector type='PropertyCollector'>props</propertyCollector></returnval>",
                "CreateContainerView" => "<returnval type='ContainerView'>view-1</returnval>",
                "RetrievePropertiesEx" => "<returnval><objects><obj type='HostSystem'>host</obj><propSet><name>name</name><val>esx01</val></propSet><propSet><name>vm</name><val/></propSet></objects></returnval>",
                _ => ""
            };
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new StringContent($"<s:Envelope xmlns:s='http://schemas.xmlsoap.org/soap/envelope/'><s:Body><{method}Response xmlns='urn:vim25'>{result}</{method}Response></s:Body></s:Envelope>")
            };
            if (method == "Login") response.Headers.Add("Set-Cookie", "vmware_soap_session=test; Path=/sdk; Secure");
            return response;
        }
    }

    private sealed class MonitoringTestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is Uri uri && uri.AbsolutePath.EndsWith("/integrity/", StringComparison.Ordinal) &&
                Guid.TryParse(uri.Segments[^2].TrimEnd('/'), out Guid deviceId))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new DeviceIntegrityView(deviceId, null, []))
                });
            }

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/internal/v1/ping/statuses")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new Dictionary<Guid, DevicePingStatus>())
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

}
