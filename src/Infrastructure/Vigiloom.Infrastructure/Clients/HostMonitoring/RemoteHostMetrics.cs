using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Infrastructure.Clients.HostMonitoring;

public sealed class RemoteHostMetrics(HttpClient client, ILogger<RemoteHostMetrics> logger) : IHostMetricHistory
{
    public Task<HostMetricPage?> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, AgentMetricKind? kind, CancellationToken token) =>
        ReadAsync<HostMetricPage>($"internal/v1/devices/{deviceId:D}/host-metrics?from={Escape(from)}&until={Escape(until)}{(cursor is null ? "" : $"&cursor={Escape(cursor)}")}{(kind is null ? "" : $"&kind={(int)kind}")}", token);

    public async Task<HostLoad[]> ReadLoadsAsync(MonitoringChangeQuery query, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/host-metrics/overview", query, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<HostLoad[]>(token) ?? throw new InvalidOperationException("Missing host loads.");
    }

    public async Task<HostMetricValue[]?> GetPerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token)
    {
        HostMetricValue[]? samples = await ReadAsync<HostMetricValue[]>(
            $"internal/v1/devices/{deviceId:D}/host-metrics/performance?from={Escape(from)}&until={Escape(until)}", token);
        if (samples is not null) return samples;
        // An older Host service exposes only the individual pages during a rolling update.
        HostMetricPage?[] pages = await Task.WhenAll(Read(AgentMetricKind.CpuTotalPercent), Read(AgentMetricKind.MemoryTotalBytes),
            Read(AgentMetricKind.MemoryAvailableBytes), Read(AgentMetricKind.VolumeTotalBytes), Read(AgentMetricKind.VolumeAvailableBytes));
        return pages.All(page => page is null) ? null : pages.SelectMany(page => page?.Items ?? []).ToArray();

        async Task<HostMetricPage?> Read(AgentMetricKind kind)
        {
            try { return await GetAsync(deviceId, from, until, null, kind, token); }
            catch (HttpRequestException exception) when (exception.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            {
                logger.LogWarning(exception, "Could not read host metric {MetricKind} for device {DeviceId}.", kind, deviceId);
                return null;
            }
        }
    }

    public Task<HostMetricSeriesPage?> GetSeriesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, int page, CancellationToken token) =>
        ReadAsync<HostMetricSeriesPage>($"internal/v1/devices/{deviceId:D}/host-metrics/series?from={Escape(from)}&until={Escape(until)}&kind={(int)kind}&page={page}", token);

    public Task<HostMetricAggregate?> AggregateAsync(Guid deviceId, Guid agentId, DateTimeOffset from, DateTimeOffset until,
        AgentMetricKind kind, string source, string? dimension, int bucketSeconds, CancellationToken token) =>
        ReadAsync<HostMetricAggregate>($"internal/v1/devices/{deviceId:D}/host-metrics/aggregate?agentId={agentId:D}&from={Escape(from)}&until={Escape(until)}&kind={(int)kind}&source={Escape(source)}{(dimension is null ? "" : $"&dimension={Escape(dimension)}")}&bucketSeconds={bucketSeconds}", token);

    private async Task<T?> ReadAsync<T>(string path, CancellationToken token) where T : class
    {
        using HttpResponseMessage response = await client.GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid host metric query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Host monitoring returned an empty metric response.");
    }

    private static string Escape(DateTimeOffset value) => Escape(value.ToString("O"));
    private static string Escape(string value) => Uri.EscapeDataString(value);
}
