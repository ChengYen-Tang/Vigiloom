using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Trace;
using Vigiloom.Infrastructure.Telemetry;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class SelfTelemetryTests(TestContext context)
{
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ExportsTracesToInternalOtlpEndpoint()
    {
        ConcurrentQueue<byte[]> exports = new();
        await using WebApplication receiver = CreateReceiver("traces", exports);
        await receiver.StartAsync(context.CancellationToken);
        string address = receiver.Urls.Single();
        using IHost host = CreateExporter("Vigiloom.Web", "Vigiloom:SelfTelemetry:Url", address);
        await host.StartAsync(context.CancellationToken);
        using HttpClient client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient();
        using HttpResponseMessage response = await client.GetAsync(address + "/work", context.CancellationToken);
        response.EnsureSuccessStatusCode();
        Assert.IsTrue(host.Services.GetRequiredService<TracerProvider>().ForceFlush(10000));
        Assert.Contains(payload => ExportTraceServiceRequest.Parser.ParseFrom(payload).ResourceSpans
            .SelectMany(resource => resource.ScopeSpans).Any(scope => scope.Spans.Count > 0), exports);
        await host.StopAsync(context.CancellationToken);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task IdleServiceExportsSelfMetricToConfiguredObservationService()
    {
        ConcurrentQueue<byte[]> exports = new();
        await using WebApplication receiver = CreateReceiver("metrics", exports);
        await receiver.StartAsync(context.CancellationToken);
        using IHost host = CreateExporter("Vigiloom.Network", "Services:Observability:Url", receiver.Urls.Single());
        await host.StartAsync(context.CancellationToken);
        Assert.IsTrue(host.Services.GetRequiredService<MeterProvider>().ForceFlush(10000));
        Assert.Contains(payload => ExportMetricsServiceRequest.Parser.ParseFrom(payload).ResourceMetrics
            .SelectMany(resource => resource.ScopeMetrics).SelectMany(scope => scope.Metrics)
            .Any(metric => metric.Name == "vigiloom.service.running"), exports);
        await host.StopAsync(context.CancellationToken);
    }

    [TestMethod]
    public void SelfTelemetryCanBeDisabled()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Vigiloom:SelfTelemetry:Enabled"] = "false" });
        builder.AddVigiloomSelfTelemetry("Vigiloom.Network");
        using IHost host = builder.Build();
        Assert.IsNull(host.Services.GetService<MeterProvider>());
    }

    private static IHost CreateExporter(string service, string setting, string address)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [setting] = address,
            ["Vigiloom:SelfTelemetry:Enabled"] = "true"
        });
        builder.AddVigiloomSelfTelemetry(service);
        return builder.Build();
    }

    private static WebApplication CreateReceiver(string signal, ConcurrentQueue<byte[]> exports)
    {
        // Keep serving concurrent exports through provider disposal, even when a connection closes before sending a request.
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        WebApplication receiver = builder.Build();
        receiver.MapGet("/work", () => Results.Ok());
        receiver.MapPost("/internal/v1/self-health", () => Results.Ok());
        receiver.MapPost("/internal/v1/self-otlp/v1/{kind}", async (string kind, HttpContext http) =>
        {
            using MemoryStream body = new();
            await http.Request.Body.CopyToAsync(body, http.RequestAborted);
            if (kind == signal) exports.Enqueue(body.ToArray());
            return Results.Ok();
        });
        return receiver;
    }
}
