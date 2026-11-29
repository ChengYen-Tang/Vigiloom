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
        var id = Guid.CreateVersion7();
        var visible = false;
        var now = DateTimeOffset.UtcNow;
        var policy = new PublishedDevicePolicy(id, "Public network", "private.example", true, true, true,
            now, 0, null, "version", "template");
        using var resources = new HttpClient(new Handler(_ => visible ? Json(policy) : new(HttpStatusCode.NotFound))) { BaseAddress = new Uri("http://resources/") };
        using var network = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/history", StringComparison.Ordinal)
            ? new(HttpStatusCode.NotFound) : Json(new PublicDevice(id, "Public network", "Operational", 2, now)))) { BaseAddress = new Uri("http://network/") };
        var networkClient = new RemoteNetworkPublicClient(network);
        var observation = new PublicObservationClient(network);
        var remote = new RemotePublicReader(resources, networkClient, observation);
        using var admission = new PublicHistoryAdmission();
        using var statusAdmission = new PublicStatusAdmission();
        IPublicStatusClient client = new ServerPublicStatusClient(new PublicReader(remote), new PublicDeviceHistoryReader(networkClient),
            new PublicServiceHistoryReader(remote, observation), admission, statusAdmission);
        var token = context.CancellationToken;
        Assert.IsNull(await client.DeviceAsync(id, token));
        visible = true;
        var published = await client.DeviceAsync(id, token);
        Assert.AreEqual("Public network", published!.Name);
        Assert.DoesNotContain("private.example", System.Text.Json.JsonSerializer.Serialize(published));
        Assert.IsNull(await client.DeviceHistoryAsync(id, now.AddHours(-1), now, token));
        for (var i = 0; i < 32; i++) await statusAdmission.Gate.WaitAsync(token);
        try { await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.DeviceAsync(id, token)); }
        finally { statusAdmission.Gate.Release(32); }
        Assert.IsNotNull(await client.DeviceAsync(id, token));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.DevicesAsync(null, 0, null, token));
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request));
    }
}
