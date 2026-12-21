using Vigiloom.Infrastructure.Clients.Network;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemotePingStatusTests(TestContext context)
{
    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 2)]
    public async Task ReadsOverviewAndFallsBackToFullStatuses(bool legacy, int expectedCalls)
    {
        Guid id = Guid.CreateVersion7();
        PingOverviewStatus overview = new("alternate.example", Reachability.Unreachable, "Down", null);
        int calls = 0;
        using HttpClient client = new(new Handler(request =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath == "/internal/v1/ping/overview-statuses")
                return legacy ? new HttpResponseMessage(HttpStatusCode.NotFound) :
                    new(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<Guid, PingOverviewStatus> { [id] = overview }) };
            Assert.AreEqual("/internal/v1/ping/statuses", request.RequestUri.AbsolutePath);
            DevicePingStatus full = new(id, [
                new("primary.example", null, "central", Reachability.Reachable, "Up", null, null, null, false),
                new("alternate.example", null, "central", Reachability.Unreachable, "Down", null, null, null, false)]);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<Guid, DevicePingStatus> { [id] = full }) };
        })) { BaseAddress = new Uri("http://network/") };
        RemotePingStatusReader reader = new(client);

        IReadOnlyDictionary<Guid, PingOverviewStatus> result = await reader.GetOverviewAsync([new(id, new byte[8], ["primary.example", "alternate.example"])],
            context.CancellationToken);
        Assert.AreEqual(overview, result[id]);
        Assert.AreEqual(expectedCalls, calls);
    }

    [TestMethod]
    public async Task ReadsStatusFromNetworkService()
    {
        Guid id = Guid.CreateVersion7();
        DevicePingStatus status = new(id, [new PingTargetStatus("example.org", null, "central", Reachability.Unknown, "Pending", null, null, null, false)]);
        using HttpClient client = new(new Handler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("/statuses", StringComparison.Ordinal)
                    ? JsonContent.Create(new Dictionary<Guid, DevicePingStatus> { [id] = status }) : JsonContent.Create(status)
            };
        })) { BaseAddress = new Uri("http://network/") };
        RemotePingStatusReader reader = new(client);
        DevicePingStatus single = await reader.GetStatusAsync(id, ["example.org"], "version", context.CancellationToken);
        IReadOnlyDictionary<Guid, DevicePingStatus> list = await reader.GetStatusesAsync([new PingDeviceSnapshot(id, new byte[8], ["example.org"])], context.CancellationToken);
        Assert.AreEqual("example.org", Assert.ContainsSingle(single.Targets).Target);
        Assert.AreEqual(id, list[id].DeviceId);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
