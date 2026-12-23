using Vigiloom.Infrastructure.Clients.HostMonitoring;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Web.HostMonitoring;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteHostMetricsTests(TestContext context)
{
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task PerformanceReadUsesCurrentOrLegacyHostRoutes(bool supportsPerformance, bool unavailableVolume)
    {
        DateTimeOffset now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        PerformanceHost handler = new(supportsPerformance, unavailableVolume, now);
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://host") };

        HostMetricValue[]? samples = await new RemoteHostMetrics(client, NullLogger<RemoteHostMetrics>.Instance)
            .GetPerformanceAsync(Guid.CreateVersion7(), now.AddHours(-1), now, context.CancellationToken);

        Assert.IsNotNull(samples);
        Assert.HasCount(supportsPerformance ? 1 : 6, handler.Calls);
        Assert.Contains("performance", handler.Calls);
        AgentMetricKind[] expected = supportsPerformance ? [AgentMetricKind.CpuTotalPercent]
            : [AgentMetricKind.CpuTotalPercent, AgentMetricKind.MemoryTotalBytes, AgentMetricKind.MemoryAvailableBytes,
                AgentMetricKind.VolumeTotalBytes, AgentMetricKind.VolumeAvailableBytes];
        Assert.AreSequenceEqual(unavailableVolume ? expected[..^1] : expected, samples.Select(sample => sample.Kind));
    }

    private sealed class PerformanceHost(bool supportsPerformance, bool unavailableVolume, DateTimeOffset now) : HttpMessageHandler
    {
        public ConcurrentBag<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/performance", StringComparison.Ordinal))
            {
                Calls.Add("performance");
                return Task.FromResult(supportsPerformance
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { Sample(AgentMetricKind.CpuTotalPercent) }) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            Calls.Add("metric");
            AgentMetricKind kind = (AgentMetricKind)int.Parse(QueryHelpers.ParseQuery(uri.Query)["kind"].ToString(), CultureInfo.InvariantCulture);
            if (unavailableVolume && kind == AgentMetricKind.VolumeAvailableBytes)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostMetricPage([Sample(kind)], null)) });
        }

        private HostMetricValue Sample(AgentMetricKind kind) => new(now.AddMinutes(-1), now, kind, "test", null, 40);
    }
}
