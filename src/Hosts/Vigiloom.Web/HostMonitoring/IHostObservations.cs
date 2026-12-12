using Vigiloom.Contracts.Agent;

namespace Vigiloom.Web.HostMonitoring;

internal interface IHostLogMonitoring
{
    Task<HostLogStatusView?> GetAsync(Guid deviceId, CancellationToken token);
}
internal interface IHostMetricHistory
{
    Task<HostMetricPage?> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, AgentMetricKind? kind, CancellationToken token);
    Task<HostMetricValue[]?> GetPerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token);
    Task<HostMetricSeriesPage?> GetSeriesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, int page, CancellationToken token);
    Task<HostMetricAggregate?> AggregateAsync(Guid deviceId, Guid agentId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, string source, string? dimension, int bucketSeconds, CancellationToken token);
}

internal interface IHostPerformanceReader
{
    Task<HostMetricValue[]?> GetPerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token);
}
