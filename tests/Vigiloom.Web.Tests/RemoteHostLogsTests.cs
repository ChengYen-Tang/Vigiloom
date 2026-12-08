using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Web.Devices;
using Vigiloom.Web.HostMonitoring;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteHostLogsTests(TestContext context)
{
    [TestMethod]
    public async Task ReadsOperationsLogsForExistingResource()
    {
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DeviceDetails device = new(id, "server", "server.local", [], true, true, false, now, now, "version");
        using HttpClient resources = new(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(device) })) { BaseAddress = new Uri("http://resources/") };
        using HttpClient operations = new(new Handler(request =>
        {
            Assert.AreEqual($"/internal/v1/host-logs/{id:D}", request.RequestUri!.AbsolutePath);
            Assert.Contains("cursor=a%2Bb%3D", request.RequestUri.Query);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostLogPage([], null)) };
        })) { BaseAddress = new Uri("http://operations/") };
        RemoteHostLogs history = new(operations, new RemoteDeviceManagement(resources));
        HostLogPage? result = await history.GetAsync(id, now.AddHours(-1), now, "a+b=", null, context.CancellationToken);
        Assert.IsNotNull(result);
        Assert.IsEmpty(result.Items);
    }

    [TestMethod]
    public async Task ReadsEvidenceFromOperationsAndReturnsNullForMissingEntry()
    {
        Guid device = Guid.CreateVersion7();
        Guid agent = Guid.CreateVersion7();
        Guid message = Guid.CreateVersion7();
        HostLogEvidenceView expected = new("system", 1, DateTimeOffset.UtcNow, "event");
        bool found = true;
        using HttpClient operations = new(new Handler(request =>
        {
            Assert.AreEqual($"/internal/v1/host-logs/{device:D}/{agent:D}/{message:D}", request.RequestUri!.AbsolutePath);
            return found ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(expected) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        })) { BaseAddress = new Uri("http://operations/") };
        HostLogEvidenceReader reader = new(operations);
        Assert.AreEqual(expected, await reader.GetAsync(device, agent, message, context.CancellationToken));
        found = false;
        Assert.IsNull(await reader.GetAsync(device, agent, message, context.CancellationToken));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
