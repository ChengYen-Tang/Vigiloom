using Vigiloom.Infrastructure.Clients.Overview;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class PublicStatusClientTests(TestContext context)
{
    [TestMethod]
    public async Task ServerFacadeUsesPublishedProjectionAndBoundsConcurrentReads()
    {
        Guid id = Guid.CreateVersion7();
        bool visible = false;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PublishedDevicePolicy policy = new(id, "Public network", "private.example", true, now, "version");
        using HttpClient resources = new(new Handler(_ => visible ? Json(policy) : new(HttpStatusCode.NotFound))) { BaseAddress = new Uri("http://resources/") };
        using HttpClient network = new(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/history", StringComparison.Ordinal)
            ? new(HttpStatusCode.NotFound) : Json(new PublicDevice(id, "Public network", "Operational", 2, now)))) { BaseAddress = new Uri("http://network/") };
        RemoteNetworkPublicClient networkClient = new(network);
        PublicObservationClient observation = new(network);
        RemotePublicReader remote = new(resources, networkClient, observation);
        using PublicHistoryAdmission admission = new();
        using PublicStatusAdmission statusAdmission = new();
        IPublicStatusClient client = new ServerPublicStatusClient(new PublicReader(remote), new PublicDeviceHistoryReader(networkClient),
            new PublicServiceHistoryReader(remote, observation), admission, statusAdmission);
        CancellationToken token = context.CancellationToken;
        Assert.IsNull(await client.DeviceAsync(id, token));
        visible = true;
        PublicDevice? published = await client.DeviceAsync(id, token);
        Assert.AreEqual("Public network", published!.Name);
        Assert.DoesNotContain("private.example", System.Text.Json.JsonSerializer.Serialize(published));
        Assert.IsNull(await client.DeviceHistoryAsync(id, now.AddHours(-1), now, token));
        for (int i = 0; i < 32; i++) await statusAdmission.Gate.WaitAsync(token);
        try { await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.DeviceAsync(id, token)); }
        finally { statusAdmission.Gate.Release(32); }
        Assert.IsNotNull(await client.DeviceAsync(id, token));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.DevicesAsync(null, 0, null, token));
    }

    [TestMethod]
    public async Task GroupLatencyFallsBackToBoundedHistoryReadsOnOlderNetworkReplicas()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PublicDevice[] devices = Enumerable.Range(1, 3).Select(index =>
            new PublicDevice(Guid.CreateVersion7(), $"Device {index}", "Operational", null, now, true)).ToArray();
        DelayedHistory handler = new(now.AddMinutes(-10));
        using HttpClient network = new(handler) { BaseAddress = new Uri("http://network/") };
        RemoteNetworkPublicClient networkClient = new(network);
        PublicObservationClient observation = new(network);
        RemotePublicReader remote = new(network, networkClient, observation);
        using PublicHistoryAdmission admission = new();
        using PublicStatusAdmission statusAdmission = new();
        IPublicStatusClient client = new ServerPublicStatusClient(new PublicReader(remote), new PublicDeviceHistoryReader(networkClient),
            new PublicServiceHistoryReader(remote, observation), admission, statusAdmission);
        Task<PublicDeviceHistory> pending = GroupLatency.ReadAsync(client, devices, 1, TimeProvider.System, context.CancellationToken);
        Assert.AreEqual(0, admission.Gate.CurrentCount);
        handler.Release.SetResult();
        PublicDeviceHistory history = await pending;
        Assert.AreEqual(3, handler.Requests);
        Assert.AreEqual(2d, history.Points.Single(point => point.AverageLatencyMilliseconds.HasValue).AverageLatencyMilliseconds);
    }

    [TestMethod]
    public async Task GroupLatencyCombinesDeviceTotalsAcrossUnevenBatches()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PublicDevice[] devices = Enumerable.Range(0, 52).Select(i =>
            new PublicDevice(Guid.CreateVersion7(), $"Device {i}", "Operational", null, now, i != 51)).ToArray();
        int requests = 0;
        using HttpClient network = new(new Handler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            return Json(new[] { ++requests == 1 ? new PublicLatencyBucket(now.AddMinutes(-10), 50, 50)
                : new PublicLatencyBucket(now.AddMinutes(-10), 52, 1) });
        })) { BaseAddress = new Uri("http://network/") };
        RemoteNetworkPublicClient networkClient = new(network);
        PublicObservationClient observation = new(network);
        RemotePublicReader remote = new(network, networkClient, observation);
        using PublicHistoryAdmission admission = new();
        using PublicStatusAdmission statusAdmission = new();
        IPublicStatusClient client = new ServerPublicStatusClient(new PublicReader(remote), new PublicDeviceHistoryReader(networkClient),
            new PublicServiceHistoryReader(remote, observation), admission, statusAdmission);
        PublicDeviceHistory history = await GroupLatency.ReadAsync(client, devices, 1, TimeProvider.System, context.CancellationToken);
        Assert.AreEqual(2, requests);
        Assert.AreEqual(PublicHistoryAdmission.Capacity, admission.Gate.CurrentCount);
        Assert.AreEqual(2d, history.Points.Single(point => point.AverageLatencyMilliseconds.HasValue).AverageLatencyMilliseconds);
    }

    private sealed class DelayedHistory(DateTimeOffset instant) : HttpMessageHandler
    {
        private int requests;
        public int Requests => requests;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post) return new(HttpStatusCode.NotFound);
            int latency = Interlocked.Increment(ref requests);
            await Release.Task.WaitAsync(token);
            return Json(new PublicDeviceHistory([new(instant, latency)]));
        }
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request));
    }
}
