using Vigiloom.Infrastructure.Clients.Platform;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Clients.Overview;
using Microsoft.Extensions.Logging.Abstractions;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteNotificationReaderTests(TestContext context)
{
    [TestMethod]
    public async Task PassesFiltersToNotificationsAndAlerts()
    {
        NotificationQuery query = new(2, "ping", new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 4));
        using HttpClient client = new(new Handler()) { BaseAddress = new Uri("http://operations/") };
        RemoteNotificationReader remote = new(client);
        Assert.AreEqual(2, (await remote.ReadAsync<NotificationPage>("notifications", query, context.CancellationToken)).Page);
        Assert.AreEqual(2, (await remote.ReadAsync<AlertEpisodePage>("alerts", query, context.CancellationToken)).Page);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TrendUsesGroupNamesAndFallsBackOnlyForOlderOperations(bool legacy)
    {
        TrendHandler handler = new(legacy);
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://test/") };
        WorkspaceAlertHistory history = new(new(client), new(client, NullLogger<RemoteResourceNames>.Instance));
        WorkspaceAlert[] points = await history.ReadAsync(handler.Group, handler.Start, handler.Start.AddHours(1), context.CancellationToken);
        Assert.AreEqual(new WorkspaceAlert(handler.Device, "device", true, handler.Start), points.Single());
        Assert.AreEqual(legacy ? 2 : 0, handler.EpisodePages);
    }

    private sealed class TrendHandler(bool legacy) : HttpMessageHandler
    {
        public Guid Group { get; } = Guid.CreateVersion7();
        public Guid Device { get; } = Guid.CreateVersion7();
        public DateTimeOffset Start { get; } = DateTimeOffset.UtcNow;
        public int EpisodePages { get; private set; }
        private readonly Guid service = Guid.CreateVersion7();
        private readonly Guid episode = Guid.CreateVersion7();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            if (legacy && uri.AbsolutePath == "/internal/v1/history/alert-trend")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            object payload = uri.AbsolutePath switch
            {
                "/internal/v1/history/alert-trend" => new AlertTrendPoint[] { new(Device, true, Start), new(service, false, Start) },
                "/internal/v1/history/alerts" => new AlertEpisodePage([
                    new(episode, "ping", Device, null, null, Start, null, null),
                    new(Guid.CreateVersion7(), "ping", Device, null, null, Start.AddHours(1), null, null),
                    new(Guid.CreateVersion7(), "service-health", service, null, null, Start, null, null)
                ], ++EpisodePages, EpisodePages == 1),
                "/internal/v1/resource-names/monitoring" when uri.Query == $"?groupId={Group:D}" =>
                    new ResourceNames(new() { [Device] = "device" }, []),
                _ => throw new InvalidOperationException(uri.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload) });
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.AreEqual("2", query["page"].ToString());
            Assert.AreEqual("ping", query["source"].ToString());
            Assert.AreEqual("2026-01-02", query["start"].ToString());
            Assert.AreEqual("2026-01-04", query["end"].ToString());
            object response = request.RequestUri.AbsolutePath switch
            {
                "/internal/v1/history/notifications" => new NotificationPage([], 2, false),
                "/internal/v1/history/alerts" => new AlertEpisodePage([], 2, false),
                _ => throw new InvalidOperationException("Unexpected notification path.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }
}
