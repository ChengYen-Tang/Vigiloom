using Vigiloom.Contracts.Agent;

namespace Vigiloom.Web.HostMonitoring;

internal interface IHostLogHistory
{
    Task<HostLogPage?> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, Guid? sourceId, CancellationToken token, HostLogFilter? filter = null);
}
