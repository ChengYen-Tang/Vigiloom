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
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var published = now.AddHours(-2);
        var policy = new PublishedServicePolicy(id, "Orders", PublicationPolicy.ServiceHistoryVersion, published, "version");
        var historyCalls = 0;
        using var resources = new HttpClient(new Handler(_ => Json(policy))) { BaseAddress = new Uri("http://resources/") };
        using var observations = new HttpClient(new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/versions", StringComparison.Ordinal)) return Json(new[] { new PublicObservationVersions(id, [1], [2]) });
            if (path.EndsWith("/time", StringComparison.Ordinal)) return Json(now);
            if (path.EndsWith("/history", StringComparison.Ordinal))
            {
                historyCalls++;
                var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                Assert.AreEqual(published, DateTimeOffset.Parse(query["from"].ToString(), System.Globalization.CultureInfo.InvariantCulture));
                Assert.AreEqual(now, DateTimeOffset.Parse(query["to"].ToString(), System.Globalization.CultureInfo.InvariantCulture));
                return Json(new ServiceHealthHistory([new(published, now, ServiceHealthState.Healthy, 0)], 1, 1));
            }
            throw new InvalidOperationException("Unexpected observation request.");
        })) { BaseAddress = new Uri("http://observability/") };
        using var network = new HttpClient(new Handler(_ => throw new InvalidOperationException("Unexpected network request."))) { BaseAddress = new Uri("http://network/") };
        var observation = new PublicObservationClient(observations);
        var reader = new PublicServiceHistoryReader(new RemotePublicReader(resources, new RemoteNetworkPublicClient(network), observation), observation);

        var daily = await reader.ReadAsync(id, now.AddDays(-1), now.AddHours(1), context.CancellationToken);
        Assert.AreEqual(published, daily!.Days[0].From);
        Assert.AreEqual(now, daily.Days[^1].To);
        Assert.IsNull(await reader.ReadPeriodsAsync(id, now.AddHours(-3), now, context.CancellationToken));
        Assert.AreEqual(1, historyCalls);

        policy = policy with { PolicyVersion = PublicationPolicy.ServiceHistoryDetailsVersion };
        var details = await reader.ReadPeriodsAsync(id, now.AddHours(-3), now, context.CancellationToken);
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
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var visible = true;
        var tooLarge = false;
        var policy = new PublishedServicePolicy(id, "Orders", PublicationPolicy.ServiceHistoryDetailsVersion, now.AddHours(-2), "version");
        using var web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/versions", StringComparison.Ordinal)) return Json(new[] { new PublicObservationVersions(id, [1], [2]) });
                    if (path.EndsWith("/time", StringComparison.Ordinal)) return Json(now);
                    if (path.EndsWith("/history", StringComparison.Ordinal)) return tooLarge
                        ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(new ServiceHealthHistory([new(now.AddHours(-1), now, ServiceHealthState.Healthy, 0)], 1, 1));
                    throw new InvalidOperationException("Unexpected observation request.");
                }));
            });
        });
        using var client = PingTestSite.Client(web);
        var from = Uri.EscapeDataString(now.AddHours(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.ToString("O"));
        var path = $"/api/v1/public/services/{id:D}/history?from={from}&to={to}";
        var periods = $"/api/v1/public/services/{id:D}/history/periods?from={from}&to={to}";
        foreach (var url in new[] { path, periods })
        {
            using var response = await client.GetAsync(url, context.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadAsStringAsync(context.CancellationToken);
            Assert.DoesNotContain("sourceId", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("environment", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unknownParticipants", body, StringComparison.OrdinalIgnoreCase);
        }
        using (var invalid = await client.GetAsync($"/api/v1/public/services/{id:D}/history?from={to}&to={from}", context.CancellationToken))
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        tooLarge = true;
        using (var oversized = await client.GetAsync(periods, context.CancellationToken)) Assert.AreEqual(HttpStatusCode.UnprocessableEntity, oversized.StatusCode);
        visible = false;
        using (var hidden = await client.GetAsync(path, context.CancellationToken)) Assert.AreEqual(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [TestMethod]
    public void DailySummaryClipsMidnightAndExcludesUnknown()
    {
        var start = new DateTimeOffset(2026, 11, 1, 23, 30, 0, TimeSpan.Zero);
        var midnight = start.AddMinutes(30);
        var end = midnight.AddMinutes(30);
        ServiceHealthInterval[] intervals =
        [
            new(start, midnight, ServiceHealthState.Healthy, 0),
            new(midnight, midnight.AddMinutes(10), ServiceHealthState.Degraded, 0),
            new(midnight.AddMinutes(10), midnight.AddMinutes(20), ServiceHealthState.Healthy, 0),
            new(midnight.AddMinutes(20), end, ServiceHealthState.Unknown, 1)
        ];
        var days = PublicServiceHistoryReader.ToDays(start, end, intervals);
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
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ServiceHealthInterval[] input =
        [
            new(start, start.AddMinutes(1), ServiceHealthState.Healthy, 0),
            new(start.AddMinutes(1), start.AddMinutes(2), ServiceHealthState.Healthy, 1),
            new(start.AddMinutes(2), start.AddMinutes(3), ServiceHealthState.Degraded, 0),
            new(start.AddMinutes(3), start.AddMinutes(4), ServiceHealthState.Unknown, 2)
        ];
        var periods = PublicServiceHistoryReader.ToPeriods(input);
        Assert.HasCount(3, periods);
        Assert.AreEqual(new PublicHealthPeriod(start, start.AddMinutes(2), "Healthy", false), periods[0]);
        Assert.AreEqual(new PublicHealthPeriod(start.AddMinutes(2), start.AddMinutes(3), "Degraded", true), periods[1]);
        var tooMany = Enumerable.Range(0, 513).Select(i => new ServiceHealthInterval(start.AddSeconds(i), start.AddSeconds(i + 1),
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
