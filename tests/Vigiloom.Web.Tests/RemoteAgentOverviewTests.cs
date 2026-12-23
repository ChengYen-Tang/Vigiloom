using Vigiloom.Infrastructure.Clients.HostMonitoring;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Web.HostMonitoring;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteAgentOverviewTests(TestContext context)
{
    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 2)]
    public async Task AgentBindingUsesSnapshotAndFallsBackDuringRollout(bool legacy, int expectedCalls)
    {
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceAgentOverview binding = new(new(id, 1, true), new(Guid.CreateVersion7(), 1, now, null));
        AgentConnectionStatus expected = new(id, AgentConnectionState.Online, now, 90);
        int calls = 0;
        using HttpClient client = new(new Handler(async (request, token) =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath == "/internal/v1/agent-connections/snapshot")
            {
                DeviceAgentOverview[]? snapshots = await request.Content!.ReadFromJsonAsync<DeviceAgentOverview[]>(cancellationToken: token);
                Assert.IsNotNull(snapshots);
                Assert.AreEqual(binding, Assert.ContainsSingle(snapshots));
                if (legacy) return new(HttpStatusCode.NotFound);
            }
            else
            {
                Assert.AreEqual("/internal/v1/agent-connections", request.RequestUri.AbsolutePath);
                Guid[]? ids = await request.Content!.ReadFromJsonAsync<Guid[]>(cancellationToken: token);
                Assert.IsNotNull(ids);
                Assert.AreEqual(id, Assert.ContainsSingle(ids));
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<Guid, AgentConnectionStatus> { [id] = expected }) };
        })) { BaseAddress = new Uri("http://host/") };
        RemoteAgentStatus remote = new(client);

        IReadOnlyDictionary<Guid, AgentConnectionStatus> result = await remote.GetConnectionsAsync([binding], context.CancellationToken);

        Assert.AreEqual(expected, result[id]);
        Assert.AreEqual(expectedCalls, calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}
