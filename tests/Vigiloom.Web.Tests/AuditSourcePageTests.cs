using Vigiloom.Infrastructure.Clients.Activity;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AuditSourcePageTests(TestContext context)
{
    [TestMethod]
    public Task AccountsAuditSafelyDisplaysSystemAndUnknownActions() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            await identity.SeedAccountAuditAsync(token);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address); builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Services:HostMonitoring:Url", "http://host"); builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Hangfire:Enabled", "false");
            });
            using HttpClient admin = PingTestSite.Client(web); await PingTestSite.LoginAsync(admin, "admin", token);
            using HttpResponseMessage response = await admin.GetAsync("/settings/audit?source=accounts", token);
            response.EnsureSuccessStatusCode();
            string body = (await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token)).Body!.TextContent;
            Assert.Contains(AuditFeedAction.PasswordResetCompleted.ToString(), body);
            Assert.Contains(AuditFeedAction.Unknown.ToString(), body); Assert.DoesNotContain("unapproved-sensitive-action", body);
        }, context.CancellationToken);

    [TestMethod]
    public Task AdministratorCanReadSelectedAuditSource() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            AuditHandler handler = new();
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Services:HostMonitoring:Url", "http://host");
                builder.UseSetting("Services:Resources:Url", "http://resources");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient<RemoteAuditQuery>().ConfigurePrimaryHttpMessageHandler(() => handler));
            });
            using HttpClient anonymous = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            using HttpClient admin = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(reader, "reader", token);
            await PingTestSite.LoginAsync(admin, "admin", token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string api = $"/api/v1/operations/audit/agent-inbox?from={Uri.EscapeDataString(now.AddDays(-1).ToString("O"))}&to={Uri.EscapeDataString(now.AddDays(1).ToString("O"))}";
            using (HttpResponseMessage response = await anonymous.GetAsync(api, token)) Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            using (HttpResponseMessage response = await reader.GetAsync(api, token)) Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            using (HttpResponseMessage response = await admin.GetAsync(api, token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore);
                OperationAuditPage? records = await response.Content.ReadFromJsonAsync<OperationAuditPage>(cancellationToken: token);
                Assert.AreEqual(new AgentInboxSettingsChanged(86400, 7, 3600, 2, "old", "new"), records!.Items.Single().AgentInboxSettings);
            }
            using (HttpResponseMessage response = await anonymous.GetAsync("/settings/audit?source=agent-inbox", token))
                Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
            using (HttpResponseMessage response = await reader.GetAsync("/settings/audit?source=agent-inbox", token))
                Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
            Assert.AreEqual("/internal/v1/audit/agent-inbox", handler.LastPath);
            using HttpResponseMessage invalidRange = await admin.GetAsync("/settings/audit?start=2026-02-02&end=2026-02-01", token);
            invalidRange.EnsureSuccessStatusCode();
            AngleSharp.Html.Dom.IHtmlDocument document = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(await invalidRange.Content.ReadAsStringAsync(token), token);
            Assert.Contains("開始日期不能晚於結束日期", document.QuerySelector("[role=alert]")?.TextContent ?? "");
        }, context.CancellationToken);

    private sealed class AuditHandler : HttpMessageHandler
    {
        public string? LastPath { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            LastPath = request.RequestUri!.AbsolutePath;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid actor = Guid.CreateVersion7();
            Guid resource = Guid.CreateVersion7();
            if (LastPath.EndsWith("publication", StringComparison.Ordinal))
            {
                OperationAuditEntry[] entries = new[] { PublicationResourceKind.Device, PublicationResourceKind.Service, PublicationResourceKind.Group }
                    .Select(kind => new OperationAuditEntry(now, actor, resource, null, Publication: new(kind, false, true, false))).ToArray();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new OperationAuditPage(entries, 1, false, false)) });
            }
            OperationAuditEntry entry = LastPath.EndsWith("agent-inbox", StringComparison.Ordinal)
                ? new(now, actor, resource, null, AgentInboxSettings: new(86400, 7, 3600, 2, "old", "new"))
                : new(now, actor, resource, new(new(true, 24, 1, 40), new(false, 6, 2, 40), "old", "new"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new OperationAuditPage([entry], 1, false, false)) });
        }
    }
}
