using Vigiloom.Infrastructure.Clients.Overview;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteObservationPublicTests(TestContext context)
{
    [TestMethod]
    public async Task ReadsPublicStatusAndHistoryAndHidesWithdrawnPublication()
    {
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool visible = true;
        bool revokeOnStatus = false;
        bool revokeOnHistory = false;
        bool changeSourceOnHistory = false;
        bool tightenPolicyOnHistory = false;
        byte[] sourceVersion = [2];
        PublishedServicePolicy? policy = new(id, "Public app", PublicationPolicy.ServiceHistoryDetailsVersion, now.AddDays(-1), "version");
        using HttpClient resources = new(new Handler(request => visible
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(policy) }
            : new HttpResponseMessage(HttpStatusCode.NotFound))) { BaseAddress = new Uri("http://resources/") };
        using HttpClient observations = new(new Handler(request =>
        {
            object body = request.RequestUri!.AbsolutePath switch
            {
                "/internal/v1/public-observation/versions" => new[] { new PublicObservationVersions(id, [1], sourceVersion) },
                "/internal/v1/public-observation/statuses" => Status(),
                "/internal/v1/public-observation/time" => now,
                _ when request.RequestUri.AbsolutePath.EndsWith("/history", StringComparison.Ordinal) => History(),
                _ => throw new InvalidOperationException("Unexpected observation path.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        })) { BaseAddress = new Uri("http://observability/") };
        object Status()
        {
            if (revokeOnStatus) visible = false;
            return new Dictionary<Guid, PublicHealthOverview>
            { [id] = new(new ServiceHealthStatus(ServiceHealthState.Healthy, 1, 0), now, false, false) };
        }
        object History()
        {
            if (revokeOnHistory) visible = false;
            if (changeSourceOnHistory) sourceVersion = [3];
            if (tightenPolicyOnHistory) policy = policy with { PolicyVersion = PublicationPolicy.BaselineVersion };
            return new ServiceHealthHistory([new(now.AddHours(-1), now, ServiceHealthState.Healthy, 0)], 1, 1);
        }
        using HttpClient network = new(new Handler(_ => throw new InvalidOperationException("Unexpected network request."))) { BaseAddress = new Uri("http://network/") };
        PublicObservationClient observation = new(observations);
        RemotePublicReader? reader = new(resources, new RemoteNetworkPublicClient(network), observation);
        Assert.AreEqual("Healthy", (await reader.ServiceAsync(id, context.CancellationToken))!.State);
        PublicServiceHistoryReader history = new(reader, observation);
        Assert.IsNotNull(await history.ReadAsync(id, now.AddHours(-1), now, context.CancellationToken));
        revokeOnStatus = true;
        Assert.IsNull(await reader.ServiceAsync(id, context.CancellationToken));
        visible = true;
        revokeOnStatus = false;
        revokeOnHistory = true;
        Assert.IsNull(await history.ReadAsync(id, now.AddHours(-1), now, context.CancellationToken));
        visible = true;
        revokeOnHistory = false;
        changeSourceOnHistory = true;
        Assert.IsNull(await history.ReadAsync(id, now.AddHours(-1), now, context.CancellationToken));
        changeSourceOnHistory = false;
        tightenPolicyOnHistory = true;
        Assert.IsNull(await history.ReadAsync(id, now.AddHours(-1), now, context.CancellationToken));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
