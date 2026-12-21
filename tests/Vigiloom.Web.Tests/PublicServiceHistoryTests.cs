using Vigiloom.Infrastructure.Clients.Overview;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.Publishing;
using Vigiloom.Web.Tests.Fixtures;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class PublicServiceHistoryTests(TestContext context)
{
    [TestMethod]
    public async Task HistoryHonorsPublicationPolicyAndClipsRequestedWindow()
    {
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset published = now.AddHours(-2);
        PublishedServicePolicy? policy = new(id, "Orders", PublicationPolicy.ServiceHistoryVersion, published, "version");
        int historyCalls = 0;
        using HttpClient resources = new(new Handler(_ => Json(policy))) { BaseAddress = new Uri("http://resources/") };
        using HttpClient observations = new(new Handler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/versions", StringComparison.Ordinal)) return Json(new[] { new PublicObservationVersions(id, [1], [2]) });
            if (path.EndsWith("/time", StringComparison.Ordinal)) return Json(now);
            if (path.EndsWith("/history", StringComparison.Ordinal))
            {
                historyCalls++;
                Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                Assert.AreEqual(published, DateTimeOffset.Parse(query["from"].ToString(), System.Globalization.CultureInfo.InvariantCulture));
                Assert.AreEqual(now, DateTimeOffset.Parse(query["to"].ToString(), System.Globalization.CultureInfo.InvariantCulture));
                return Json(new ServiceHealthHistory([new(published, now, ServiceHealthState.Healthy, 0)], 1, 1));
            }
            throw new InvalidOperationException("Unexpected observation request.");
        })) { BaseAddress = new Uri("http://observability/") };
        using HttpClient network = new(new Handler(_ => throw new InvalidOperationException("Unexpected network request."))) { BaseAddress = new Uri("http://network/") };
        PublicObservationClient observation = new(observations);
        PublicServiceHistoryReader reader = new(new RemotePublicReader(resources, new RemoteNetworkPublicClient(network), observation), observation);

        PublicServiceHistory? daily = await reader.ReadAsync(id, now.AddDays(-1), now.AddHours(1), context.CancellationToken);
        Assert.AreEqual(published, daily!.Days[0].From);
        Assert.AreEqual(now, daily.Days[^1].To);
        Assert.IsNull(await reader.ReadPeriodsAsync(id, now.AddHours(-3), now, context.CancellationToken));
        Assert.AreEqual(1, historyCalls);

        policy = policy with { PolicyVersion = PublicationPolicy.ServiceHistoryDetailsVersion };
        PublicServiceHealthPeriods? details = await reader.ReadPeriodsAsync(id, now.AddHours(-3), now, context.CancellationToken);
        Assert.AreEqual("Healthy", Assert.ContainsSingle(details!.Periods).State);
        policy = policy with { PolicyVersion = PublicationPolicy.BaselineVersion };
        Assert.IsNull(await reader.ReadAsync(id, now.AddHours(-3), now, context.CancellationToken));
        Assert.IsNull(await reader.ReadPeriodsAsync(id, now.AddHours(-3), now, context.CancellationToken));
        Assert.AreEqual(2, historyCalls);
        policy = policy with { PublicSince = null };
        Assert.IsNull(await reader.ReadAsync(id, now.AddHours(-3), now, context.CancellationToken));
    }

    [TestMethod]
    public async Task PublicHttpHistoryKeepsItsContractAndOmitsInternalDetails()
    {
        Guid id = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool visible = true;
        bool tooLarge = false;
        PublishedServicePolicy policy = new(id, "Orders", PublicationPolicy.ServiceHistoryDetailsVersion, now.AddHours(-2), "version");
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Services:Resources:Url", "http://resources");
            builder.UseSetting("Services:Observability:Url", "http://observability");
            builder.UseSetting("Services:Network:Url", "http://network");
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<RemotePublicReader>().ConfigurePrimaryHttpMessageHandler(() => new Handler(_ =>
                    visible ? Json(policy) : new HttpResponseMessage(HttpStatusCode.NotFound)));
                services.AddHttpClient<PublicObservationClient>().ConfigurePrimaryHttpMessageHandler(() => new Handler(request =>
                {
                    string path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/versions", StringComparison.Ordinal)) return Json(new[] { new PublicObservationVersions(id, [1], [2]) });
                    if (path.EndsWith("/time", StringComparison.Ordinal)) return Json(now);
                    if (path.EndsWith("/history", StringComparison.Ordinal)) return tooLarge
                        ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(new ServiceHealthHistory([new(now.AddHours(-1), now, ServiceHealthState.Healthy, 0)], 1, 1));
                    throw new InvalidOperationException("Unexpected observation request.");
                }));
            });
        });
        using HttpClient client = PingTestSite.Client(web);
        string from = Uri.EscapeDataString(now.AddHours(-1).ToString("O"));
        string to = Uri.EscapeDataString(now.ToString("O"));
        string path = $"/api/v1/public/services/{id:D}/history?from={from}&to={to}";
        string periods = $"/api/v1/public/services/{id:D}/history/periods?from={from}&to={to}";
        foreach (string? url in new[] { path, periods })
        {
            using HttpResponseMessage response = await client.GetAsync(url, context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            string body = await response.Content.ReadAsStringAsync(context.CancellationToken);
            Assert.DoesNotContain("sourceId", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("environment", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unknownParticipants", body, StringComparison.OrdinalIgnoreCase);
        }
        using (HttpResponseMessage invalid = await client.GetAsync($"/api/v1/public/services/{id:D}/history?from={to}&to={from}", context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        tooLarge = true;
        using (HttpResponseMessage oversized = await client.GetAsync(periods, context.CancellationToken)) Assert.AreEqual(HttpStatusCode.UnprocessableEntity, oversized.StatusCode);
        visible = false;
        using (HttpResponseMessage hidden = await client.GetAsync(path, context.CancellationToken)) Assert.AreEqual(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [TestMethod]
    public void DailySummaryClipsMidnightAndExcludesUnknown()
    {
        DateTimeOffset start = new(2026, 11, 1, 23, 30, 0, TimeSpan.Zero);
        DateTimeOffset midnight = start.AddMinutes(30);
        DateTimeOffset end = midnight.AddMinutes(30);
        ServiceHealthInterval[] intervals =
        [
            new(start, midnight, ServiceHealthState.Healthy, 0),
            new(midnight, midnight.AddMinutes(10), ServiceHealthState.Degraded, 0),
            new(midnight.AddMinutes(10), midnight.AddMinutes(20), ServiceHealthState.Healthy, 0),
            new(midnight.AddMinutes(20), end, ServiceHealthState.Unknown, 1)
        ];
        IReadOnlyList<PublicHealthDay>? days = PublicServiceHistoryReader.ToDays(start, end, intervals);
        Assert.HasCount(2, days);
        Assert.AreEqual(midnight, days[0].To);
        Assert.AreEqual("Degraded", days[1].State);
        Assert.AreEqual(0.5, days[1].Availability!.Value, 0.000001);
        Assert.AreEqual(2.0 / 3.0, days[1].Coverage, 0.000001);
        Assert.IsTrue(PublicServiceHistoryReader.Valid(start, start.AddDays(90)));
        Assert.IsFalse(PublicServiceHistoryReader.Valid(start, start.AddDays(90).AddTicks(1)));
    }

    [TestMethod]
    public void PeriodsMergeEquivalentStatesAndRejectOversizedResults()
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ServiceHealthInterval[] input =
        [
            new(start, start.AddMinutes(1), ServiceHealthState.Healthy, 0),
            new(start.AddMinutes(1), start.AddMinutes(2), ServiceHealthState.Healthy, 1),
            new(start.AddMinutes(2), start.AddMinutes(3), ServiceHealthState.Degraded, 0),
            new(start.AddMinutes(3), start.AddMinutes(4), ServiceHealthState.Unknown, 2)
        ];
        IReadOnlyList<PublicHealthPeriod> periods = PublicServiceHistoryReader.ToPeriods(input);
        Assert.HasCount(3, periods);
        Assert.AreEqual(new PublicHealthPeriod(start, start.AddMinutes(2), "Healthy", false), periods[0]);
        Assert.AreEqual(new PublicHealthPeriod(start.AddMinutes(2), start.AddMinutes(3), "Degraded", true), periods[1]);
        ServiceHealthInterval[] tooMany = Enumerable.Range(0, 513).Select(i => new ServiceHealthInterval(start.AddSeconds(i), start.AddSeconds(i + 1),
            i % 2 == 0 ? ServiceHealthState.Healthy : ServiceHealthState.Unhealthy, 0)).ToArray();
        Assert.HasCount(512, PublicServiceHistoryReader.ToPeriods(tooMany[..512]));
        Assert.ThrowsExactly<HealthHistoryTooLargeException>(() => PublicServiceHistoryReader.ToPeriods(tooMany));
        Assert.IsTrue(PublicServiceHistoryReader.ValidPeriods(start, start.AddDays(1)));
        Assert.IsFalse(PublicServiceHistoryReader.ValidPeriods(start, start.AddDays(1).AddTicks(1)));
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
