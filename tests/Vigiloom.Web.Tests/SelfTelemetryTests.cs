using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using Vigiloom.Infrastructure.Telemetry;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class SelfTelemetryTests(TestContext context)
{
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ExportsTracesToInternalOtlpEndpoint()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vigiloom:SelfTelemetry:Url"] = $"http://127.0.0.1:{port}", ["Vigiloom:SelfTelemetry:Enabled"] = "true"
        });
        builder.AddVigiloomSelfTelemetry("Vigiloom.Web");
        using IHost host = builder.Build();
        await host.StartAsync(context.CancellationToken);
        using HttpClient client = new();
        Task<HttpResponseMessage> work = client.GetAsync($"http://127.0.0.1:{port}/work", context.CancellationToken);
        Assert.StartsWith("GET /work ", await RespondToTelemetryAsync(listener, context.CancellationToken));
        using HttpResponseMessage response = await work;
        response.EnsureSuccessStatusCode();
        Task<bool> flush = Task.Run(() => host.Services.GetRequiredService<TracerProvider>().ForceFlush(10000), context.CancellationToken);
        string path = await RespondToTelemetryAsync(listener, context.CancellationToken);
        Assert.StartsWith("POST /internal/v1/self-otlp/v1/traces ", path);
        Assert.IsTrue(await flush);
        await StopHostAsync(host, listener, context.CancellationToken);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task IdleServiceExportsSelfMetricToConfiguredObservationService()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        { ["Services:Observability:Url"] = $"http://127.0.0.1:{port}", ["Vigiloom:SelfTelemetry:Enabled"] = "true" });
        builder.AddVigiloomSelfTelemetry("Vigiloom.Network");
        using IHost host = builder.Build();
        await host.StartAsync(context.CancellationToken);
        Task<bool> flush = Task.Run(() => host.Services.GetRequiredService<MeterProvider>().ForceFlush(10000), context.CancellationToken);
        Assert.StartsWith("POST /internal/v1/self-otlp/v1/metrics ", await RespondToTelemetryAsync(listener, context.CancellationToken));
        Assert.IsTrue(await flush);
        await StopHostAsync(host, listener, context.CancellationToken);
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

    private static async Task StopHostAsync(IHost host, TcpListener listener, CancellationToken token)
    {
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task responder = Task.Run(async () =>
        {
            try
            {
                while (!stopping.IsCancellationRequested) await RespondAsync(listener, stopping.Token);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (SocketException) when (stopping.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (stopping.IsCancellationRequested) { }
        }, CancellationToken.None);
        try
        {
            await host.StopAsync(token);
            host.Dispose();
        }
        finally
        {
            await stopping.CancelAsync();
            listener.Stop();
            await responder;
        }
    }

    private static async Task<string> RespondToTelemetryAsync(TcpListener listener, CancellationToken token)
    {
        string request;
        do
        {
            request = await RespondAsync(listener, token);
        } while (request.StartsWith("POST /internal/v1/self-health ", StringComparison.Ordinal));
        return request;
    }

    private static async Task<string> RespondAsync(TcpListener listener, CancellationToken token)
    {
        using TcpClient connection = await listener.AcceptTcpClientAsync(token);
        await using NetworkStream stream = connection.GetStream();
        using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
        string request = await reader.ReadLineAsync(token) ?? throw new InvalidOperationException("Missing HTTP request.");
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
        return request;
    }
}
