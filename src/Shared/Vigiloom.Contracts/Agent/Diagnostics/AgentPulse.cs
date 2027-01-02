namespace Vigiloom.Contracts.Agent.Diagnostics;

/// <summary>Local progress observed by the Updater, independent of successful Gateway calls.</summary>
public sealed record AgentPulse(int ProcessId, string? Version, DateTimeOffset StartedAt, DateTimeOffset RecordedAt,
    int HeartbeatSeconds, DateTimeOffset? HeartbeatAttempt, DateTimeOffset? HeartbeatAccepted,
    string? HeartbeatResult, DateTimeOffset? CollectedAt, DateTimeOffset? DeliveredAt,
    string? DeliveryResult, double? CpuPercent, long? WorkingSetBytes, bool Stopping);
