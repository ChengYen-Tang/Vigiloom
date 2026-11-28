using Vigiloom.Contracts.Resources;

namespace Vigiloom.Contracts.Agent;

public sealed record SecurityAgentObservation(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset? LastHeartbeatAt,
    int HeartbeatSafetyIntervalSeconds, Guid? QueueReportEpoch, long? QueueReportSequence,
    Guid? InventoryConfigurationEpoch, long? InventoryConfigurationSequence, DateTimeOffset? InventoryConfigurationReportedAt, string? InventoryConfigurationJson,
    Guid? IntegrityConfigurationEpoch, long? IntegrityConfigurationSequence, DateTimeOffset? IntegrityConfigurationReportedAt, string? IntegrityConfigurationJson,
    DateTimeOffset? BaselineConfigurationReportedAt, string? BaselineConfigurationJson);
public sealed record SecurityObservation(DeviceAgentState Device, SecurityAgentObservation? Agent);
public sealed record HostLogStatusView(DateTimeOffset ReceivedAt, int OfflineAfterSeconds, AgentLogStatusReport Report);
