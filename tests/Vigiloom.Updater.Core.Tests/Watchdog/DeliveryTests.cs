using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Updater.Core.Watchdog;

namespace Vigiloom.Updater.Core.Tests.Watchdog;

[TestClass]
public sealed class DeliveryTests(TestContext context)
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vigiloom-watchdog-");

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    [TestMethod]
    public async Task OnlyRequestedEvidenceIsSentAndLostAcknowledgementCanBeRetried()
    {
        Guid device = Guid.CreateVersion7();
        IncidentSpool spool = new(root.FullName, device, Guid.CreateVersion7());
        Observation failure = new(DateTimeOffset.UtcNow.AddMinutes(-1), AgentCondition.Failed, default, null, 0, false, false);
        await spool.ObserveAsync(failure, context.CancellationToken);
        await spool.ObserveAsync(failure with { At = DateTimeOffset.UtcNow }, context.CancellationToken);
        Guid incident = spool.Pending.Single().Id;
        Handler handler = new(incident);
        using HttpClient client = new(handler);
        DiagnosticDelivery delivery = new(client, new("https://localhost/base/"), device, "1.0.0");
        DeliveryReceipt? uploaded = await delivery.SendAsync(spool, IncidentSpool.Sample(failure), null,
            "previous", "current", context.CancellationToken);
        Assert.IsNotNull(uploaded);
        Assert.IsEmpty(uploaded.Acknowledged);
        Assert.AreEqual(1, handler.Uploads);
        Assert.IsNotNull(spool.Package(incident));
        DeliveryReceipt? replay = await delivery.SendAsync(spool, IncidentSpool.Sample(failure), null,
            "current", null, context.CancellationToken);
        Assert.IsNotNull(replay);
        Assert.AreEqual(incident, replay.Acknowledged.Single().Id);
        Assert.AreEqual(1, handler.Uploads);
        Assert.IsNull(client.DefaultRequestHeaders.Authorization);
    }

    private sealed class Handler(Guid id) : HttpMessageHandler
    {
        public int Uploads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization?.Parameter == "previous") return new(HttpStatusCode.Unauthorized);
            Assert.AreEqual("current", request.Headers.Authorization?.Parameter);
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.IsTrue(request.Content?.Headers.ContentLength > 0);
            const string prefix = "/base/api/v1/agent/diagnostics";
            if (request.RequestUri!.AbsolutePath == prefix)
            {
                WatchdogReport? report = await request.Content!.ReadFromJsonAsync<WatchdogReport>(cancellationToken);
                Assert.IsNotNull(report);
                Assert.AreEqual(id, report.Incidents.Single().Incident.Id);
                WatchdogResponse response = Uploads == 0 ? new([], id, null) : new([id], null, null);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
            }
            Assert.AreEqual($"{prefix}/{id:D}", request.RequestUri.AbsolutePath);
            Assert.AreEqual("application/gzip", request.Content!.Headers.ContentType?.MediaType);
            Assert.AreEqual(id, IncidentSpool.Unpack(await request.Content.ReadAsByteArrayAsync(cancellationToken)).Id);
            ++Uploads;
            return new(HttpStatusCode.NoContent);
        }
    }
}
