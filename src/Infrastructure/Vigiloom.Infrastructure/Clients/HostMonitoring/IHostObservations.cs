using Vigiloom.Contracts.Agent;

namespace Vigiloom.Infrastructure.Clients.HostMonitoring;

public interface IHostLogMonitoring
{
    Task<HostLogStatusView?> GetAsync(Guid deviceId, CancellationToken token);
}
public interface IHostMetricHistory
{
    Task<HostMetricPage?> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, AgentMetricKind? kind, CancellationToken token);
    Task<HostMetricValue[]?> GetPerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token);
    Task<HostMetricSeriesPage?> GetSeriesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, int page, CancellationToken token);
    Task<HostMetricAggregate?> AggregateAsync(Guid deviceId, Guid agentId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, string source, string? dimension, int bucketSeconds, CancellationToken token);
}
