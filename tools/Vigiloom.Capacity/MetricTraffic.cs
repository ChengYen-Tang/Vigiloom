extern alias ObservabilityHost;

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Application.Telemetry.Stability;

namespace Vigiloom.Capacity;

internal sealed class MetricTraffic(string connection, ushort port) : IAsyncDisposable
{
    private const string Path = "/api/v1/otlp/v1/metrics";
    private readonly WebApplicationFactory<ObservabilityHost::Program> server =
        ProbeServer.Start<ObservabilityHost::Program>(new()
        {
            ["ConnectionStrings:Observability"] = connection,
            ["ConnectionStrings:Garnet"] = $"127.0.0.1:{port},connectTimeout=3000,asyncTimeout=3000"
        });
    private long sentBytes;
    private HttpClient? gateway;

    public void Connect(HttpClient client)
    {
        gateway = client;
        gateway.Timeout = TimeSpan.FromSeconds(20);
    }

    public void Configure(Dictionary<string, string?> settings)
    {
        string address = ProbeServer.Address(server.Services);
        settings["Vigiloom:Gateway:SourceIdentityAddress"] = address;
        settings["ReverseProxy:Clusters:observability:Destinations:receiver:Address"] = address;
        const string route = "ReverseProxy:Routes:otlp:";
        settings[route + "ClusterId"] = "observability";
        settings[route + "AuthorizationPolicy"] = "anonymous";
        settings[route + "Match:Path"] = Path;
        settings[route + "Match:Methods:0"] = "POST";
        settings[route + "Transforms:0:RequestHeaderRemove"] = "Authorization";
        settings[route + "Transforms:1:RequestHeaderRemove"] = "Cookie";
    }

    public async Task SendAsync(int index, ScopeMetrics scope, CancellationToken token)
    {
        ExportMetricsServiceRequest request = Create(index, scope);
        byte[] bytes = request.ToByteArray();
        Interlocked.Add(ref sentBytes, bytes.Length);
        using ByteArrayContent content = new(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        using HttpResponseMessage response = await gateway!.PostAsync(Path, content, token);
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentType?.MediaType != "application/x-protobuf")
            throw new InvalidOperationException($"OTLP metrics returned {response.StatusCode}.");
        ExportMetricsServiceResponse receipt = ExportMetricsServiceResponse.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(token));
        if (receipt.PartialSuccess is not null)
            throw new InvalidOperationException($"OTLP partial success: {receipt.PartialSuccess.RejectedDataPoints} rejected points.");
    }

    private static ExportMetricsServiceRequest Create(int index, ScopeMetrics scope)
    {
        ResourceMetrics resource = new() { Resource = new(), ScopeMetrics = { scope } };
        resource.Resource.Attributes.Add([
            new() { Key = "service.name", Value = new() { StringValue = $"orders-{index}" } },
            new() { Key = "deployment.environment.name", Value = new() { StringValue = "prod" } },
            new() { Key = "service.instance.id", Value = new() { StringValue = "node-1" } }
        ]);
        return new() { ResourceMetrics = { resource } };
    }

    public async Task VerifyAsync(Guid[] services, int rounds, ScopeMetrics last, CancellationToken token)
    {
        DiagnosticBuffer buffer = server.Services.GetRequiredService<DiagnosticBuffer>();
        await Parallel.ForAsync(0, services.Length, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token },
            async (index, ct) =>
            {
                Guid id = services[index];
                DateTimeOffset received = await buffer.LastReceivedAsync(id, DiagnosticSignal.Metric, ct)
                    ?? throw new InvalidOperationException("Missing diagnostic reception timestamp.");
                DiagnosticMinute minute = await buffer.ReadMinuteAsync(id, received, ct);
                DiagnosticBatch batch = minute.Batches.Last();
                if (minute.Incomplete || batch.Signal != DiagnosticSignal.Metric || batch.ReceivedAt != received ||
                    batch.InstanceId is null || !batch.Payload.AsSpan().SequenceEqual(Create(index, last).ToByteArray()))
                    throw new InvalidOperationException($"Service {index} has incomplete or stale diagnostic metrics.");
            });
        Console.WriteLine(JsonSerializer.Serialize(new { name = "otlp", exports = services.Length * rounds, sentBytes }));
    }

    public ValueTask DisposeAsync()
    {
        gateway?.Dispose();
        return server.DisposeAsync();
    }
}
