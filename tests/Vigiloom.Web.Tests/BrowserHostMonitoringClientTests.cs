using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Web.Client.Components;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class BrowserHostMonitoringClientTests
{
    [TestMethod]
    public async Task Metrics_OmitsAbsentCursorAndSendsKind()
    {
        CapturingHandler handler = new(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostMetricPage([], null)) });
        using HttpClient http = new(handler) { BaseAddress = new Uri("https://localhost/") };
        IHostMonitoringClient client = Create(http);
        Guid id = Guid.CreateVersion7();
        await client.GetMetricsAsync(id, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, null, AgentMetricKind.CpuTotalPercent, TestContext.CancellationToken);
        Assert.IsNotNull(handler.LastUri);
        Assert.DoesNotContain("cursor=", handler.LastUri.Query);
        Assert.Contains("kind=1", handler.LastUri.Query);
    }

    [TestMethod]
    public async Task InventoryChanges_EncodesCursorAndSource()
    {
        CapturingHandler? handler = new(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new InventoryChangePage([], null)) });
        using HttpClient http = new(handler) { BaseAddress = new Uri("https://localhost/") };
        IHostMonitoringClient client = Create(http);
        Guid id = Guid.CreateVersion7();
        await client.GetInventoryChangesAsync(id, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, InventorySource.WindowsSoftware32, "a+b/=", TestContext.CancellationToken);
        Assert.IsNotNull(handler.LastUri);
        Assert.Contains($"source={(int)InventorySource.WindowsSoftware32}", handler.LastUri.Query);
        Assert.Contains("cursor=a%2Bb%2F%3D", handler.LastUri.Query);
        handler.Response = new(HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.GetInventoryChangesAsync(id, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, null, null, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task InventoryChunk_NotFoundIsDistinctFromUnauthorized()
    {
        CapturingHandler? handler = new(new HttpResponseMessage(HttpStatusCode.NotFound));
        using HttpClient http = new(handler) { BaseAddress = new Uri("https://localhost/") };
        IHostMonitoringClient client = Create(http);
        Guid id = Guid.CreateVersion7();
        Guid snapshot = Guid.CreateVersion7();
        Assert.IsNull(await client.GetInventoryChunkAsync(id, Vigiloom.Contracts.Agent.Inventory.InventorySource.HostProcesses, snapshot, 0, TestContext.CancellationToken));
        handler.Response = new(HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.GetInventoryChunkAsync(id, Vigiloom.Contracts.Agent.Inventory.InventorySource.HostProcesses, snapshot, 0, TestContext.CancellationToken));
    }

    public TestContext TestContext { get; set; } = null!;
    private static IHostMonitoringClient Create(HttpClient http)
    {
        Type? type = typeof(TimeSeriesChart).Assembly.GetType("Vigiloom.Web.Client.Services.BrowserHostMonitoringClient", throwOnError: true)!;
        return (IHostMonitoringClient)Activator.CreateInstance(type, http)!;
    }
    private sealed class CapturingHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public HttpResponseMessage Response { get; set; } = response;
        public Uri? LastUri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { LastUri = request.RequestUri; return Task.FromResult(Response); }
    }
}
