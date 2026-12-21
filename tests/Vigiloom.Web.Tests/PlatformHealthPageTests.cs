using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Diagnostics;
using Vigiloom.Web.Services;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class PlatformHealthPageTests(TestContext context)
{
    [TestMethod]
    public Task AdministratorSeesIndependentWorkerHealth() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using IdentityTestService identity = await IdentityTestService.StartAsync(database.ConnectionString, token);
            using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Services:Identity:Url", identity.Address);
                builder.UseSetting("Services:Operations:Url", "http://operations");
                builder.UseSetting("Services:Observability:Url", "http://observability");
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddHttpClient<RemoteJobOverview>().ConfigurePrimaryHttpMessageHandler(() => new DiagnosticsHandler());
                    services.AddHttpClient<ReceptionManagement>().ConfigurePrimaryHttpMessageHandler(() => new ReceptionHandler());
                    services.RemoveAll<IAgentReceiverMonitoring>(); services.AddSingleton<IAgentReceiverMonitoring>(new Receiver());
                });
            });
            using HttpClient admin = PingTestSite.Client(web);
            using HttpClient reader = PingTestSite.Client(web);
            await PingTestSite.LoginAsync(admin, "admin", token);
            await PingTestSite.LoginAsync(reader, "reader", token);
            using (HttpResponseMessage denied = await reader.GetAsync("/settings/jobs", token))
            {
                Assert.AreEqual(HttpStatusCode.Redirect, denied.StatusCode);
                Assert.Contains("/account/access-denied", denied.Headers.Location?.OriginalString ?? "");
            }
            using HttpResponseMessage response = await admin.GetAsync("/settings/jobs", token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            AngleSharp.Html.Dom.IHtmlDocument? page = await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(token), token);
            Assert.Contains("平台健康", page.Body!.TextContent);
            Assert.Contains("排程器", page.Body.TextContent);
            Assert.Contains("彙整主機效能", page.Body.TextContent);
            Assert.AreEqual("失敗", page.QuerySelector(".job-table .badge.bad")?.TextContent);
            Assert.Contains("1234", page.Body.TextContent);
            using HttpResponseMessage diagnostics = await admin.GetAsync("/api/v1/operations/platform-status", token);
            diagnostics.EnsureSuccessStatusCode();
            PlatformStatusSnapshot? snapshot = await diagnostics.Content.ReadFromJsonAsync<PlatformStatusSnapshot>(token);
            Assert.IsNotNull(snapshot?.Workers);
            WorkerDiagnosticInfo worker = Assert.ContainsSingle(snapshot.Workers.Workers);
            Assert.AreEqual(ScannerDiagnosticFailure.None, worker.Ping.FailureKind);
            Assert.AreEqual(ScannerDiagnosticFailure.Timeout, worker.Speed.FailureKind);
        }, context.CancellationToken);

    private sealed class Receiver : IAgentReceiverMonitoring
    {
        public Task<DateTimeOffset?> LastCommittedBatchAsync(CancellationToken token) => Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
    }
    private sealed class ReceptionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<SourceReceptionSummary>()) });
    }
    private sealed class DiagnosticsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object response = request.RequestUri!.AbsolutePath switch
            {
                "/internal/v1/diagnostics/jobs" => new WorkOverview(2, 0, 0, 1, 0, 3, 0,
                    [new("彙整主機效能", "失敗", DateTimeOffset.UtcNow, "工作執行逾時。", "1234")]),
                "/health/ready" => new { },
                "/internal/v1/diagnostics/scheduler" => new SchedulerHeartbeatsInfo(DateTimeOffset.UtcNow, [DateTimeOffset.UtcNow]),
                "/internal/v1/diagnostics/workers" => new WorkerDiagnosticsInfo(DateTimeOffset.UtcNow,
                    [new(Guid.CreateVersion7(), null, null, new(null, null, 0, ScannerDiagnosticFailure.None), new(null, null, 1, ScannerDiagnosticFailure.Timeout))]),
                _ => throw new InvalidOperationException("Unexpected diagnostics request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }
}
