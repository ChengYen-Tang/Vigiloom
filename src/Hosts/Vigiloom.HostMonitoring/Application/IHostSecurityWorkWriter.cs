using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Persists the security delivery request in the Host receipt transaction.</summary>
public interface IHostSecurityWorkWriter
{
    Task WriteAsync(HostMonitoringDbContext db, HostSecurityBatchReady batch, CancellationToken token);
    Task WriteInventoryAsync(HostMonitoringDbContext db, HostSecurityBatch batch, InventoryChunk chunk, CancellationToken token);
    Task WriteStartAsync(HostMonitoringDbContext db, YaraScanStarted started, CancellationToken token);
}
