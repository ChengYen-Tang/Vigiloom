using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Network.Application;

namespace Vigiloom.Network.Tests;

[TestClass]
public sealed class RemoteDevicePingSourceTests
{
    public TestContext TestContext { get; set; } = null!;
    [TestMethod]
    public async Task ReadsAndVerifiesTargetsFromResourceService()
    {
        Guid id = Guid.CreateVersion7();
        byte[] version = [1, 2, 3];
        Handler handler = new(async request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/internal/v1/ping-targets")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new PingDeviceSnapshot(id, version, ["example.org"]) }) };
            if (request.Method == HttpMethod.Post)
            {
                PingTargetVerification? target = await request.Content!.ReadFromJsonAsync<PingTargetVerification>(cancellationToken: TestContext.CancellationToken);
                Assert.IsNotNull(target);
                Assert.AreEqual(id, target.DeviceId);
                CollectionAssert.AreEqual(version, target.Version);
                return new HttpResponseMessage(target.Target == "example.org" ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }
            Assert.AreEqual($"/internal/v1/devices/{id:D}/monitoring-context", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceMonitoringContext("Example", [])) };
        });
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources/") };
        RemoteDevicePingSource source = new(client);
        List<PingDeviceSnapshot> found = new();
        await foreach (PingDeviceSnapshot? item in source.ReadEnabledAsync(TestContext.CancellationToken)) found.Add(item);
        Assert.AreEqual(id, Assert.ContainsSingle(found).Id);
        Assert.IsTrue(await source.IsCurrentAsync(id, version, "example.org", TestContext.CancellationToken));
        Assert.IsFalse(await source.IsCurrentAsync(id, version, "old.example.org", TestContext.CancellationToken));
        Assert.AreEqual("Example", (await source.GetContextAsync(id, TestContext.CancellationToken)).Name);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
