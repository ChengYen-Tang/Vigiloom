using Vigiloom.Contracts.Agent;

namespace Vigiloom.Web.HostMonitoring;

internal interface IHostPerformanceReader
{
    Task<HostMetricValue[]?> GetPerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token);
}
