using Vigiloom.Infrastructure.Clients.Management;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Services;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteReceptionTests(TestContext context)
{
    [TestMethod]
    public async Task OverviewAndRejectionsUseObservationService()
    {
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using HttpClient http = new(new Handler(id, now)) { BaseAddress = new Uri("http://observability/") };
        ReceptionManagement client = new(http);
        IReadOnlyList<SourceReceptionSummary> sources = await client.ListAsync(2, context.CancellationToken);
        Assert.AreEqual(id, sources.Single().SourceId);
        Assert.AreEqual(now, sources[0].LastLogAt);
        IReadOnlyList<ReceptionRejectionCount> rejected = await client.RejectionsAsync(context.CancellationToken);
        Assert.AreEqual(7L, rejected.Single().Count);
    }

    private sealed class Handler(Guid id, DateTimeOffset now) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object body = request.RequestUri!.PathAndQuery switch
            {
                "/internal/v1/reception?page=2" => new[] { new SourceReceptionSummary(id, "Source", null, now, null, null) },
                "/internal/v1/reception/rejections" => new[] { new ReceptionRejectionCount(1, 7, now, now, null, null, null) },
                _ => throw new InvalidOperationException("Unexpected reception path.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
        }
    }
}
