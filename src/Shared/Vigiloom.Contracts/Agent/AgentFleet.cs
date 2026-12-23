using Vigiloom.Contracts.Devices;

namespace Vigiloom.Contracts.Agent;

public sealed record FleetQuery(bool History, int Offset, Guid? Group = null, string? Search = null,
    string? Platform = null, string? Version = null, AgentConnectionState? Connection = null, bool Selection = false);
public sealed record FleetGroup(Guid Id, string Name);
public sealed record FleetPackage(Guid Id, string Version, string RuntimeIdentifier);
public sealed record FleetPage(FleetRow[] Rows, int? NextOffset, FleetGroup[] Groups, FleetPackage[] Packages);
public sealed record FleetRow(Guid AgentId, Guid DeviceId, string Name, string Address, string Revision,
    FleetRuntime? Runtime, AgentConnectionState Connection, string? Target, DateTimeOffset? AssignedAt,
    bool Current, AgentUpdateReceiptView? Receipt)
{
    public static bool CanRetry(AgentUpdateReceiptView? receipt) => receipt is
        { RetryAllowed: true, Result: AgentUpdateResultKind.Failed or AgentUpdateResultKind.RollbackFailed or AgentUpdateResultKind.RolledBack };
}
public sealed record FleetRuntime(Guid AgentId, string? Version, string? Platform, AgentCpuFeatures? Cpu,
    DateTimeOffset? Heartbeat, int Interval, int? Failures);
public sealed record FleetLookup(Guid[] Agents, Guid[] Updates);
public sealed record FleetObservations(FleetRuntime[] Runtimes, AgentUpdateReceiptView[] Receipts);

public sealed record FleetChange(Guid AgentId, Guid PackageId, string Revision);
public sealed record FleetCommand(Guid ActorId, FleetChange[] Changes);
public sealed record FleetOutcome(Guid AgentId, VersionAssignmentResult Result);
public interface IAgentFleetClient
{
    Task<FleetPage> ReadAsync(FleetQuery query, CancellationToken token);
    Task<FleetOutcome[]> AssignAsync(FleetChange[] changes, CancellationToken token);
}
