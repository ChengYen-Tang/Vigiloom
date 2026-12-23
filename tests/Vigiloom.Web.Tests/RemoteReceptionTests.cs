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
    public async Task RejectionsUseObservationService()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using HttpClient http = new(new Handler(now)) { BaseAddress = new Uri("http://observability/") };
        ReceptionManagement client = new(http);
        IReadOnlyList<ReceptionRejectionCount> rejected = await client.RejectionsAsync(context.CancellationToken);
        Assert.AreEqual(7L, rejected.Single().Count);
    }

    private sealed class Handler(DateTimeOffset now) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object body = request.RequestUri!.PathAndQuery switch
            {
                "/internal/v1/reception/rejections" => new[] { new ReceptionRejectionCount(1, 7, now, now, null) },
                _ => throw new InvalidOperationException("Unexpected reception path.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
        }
    }
}
