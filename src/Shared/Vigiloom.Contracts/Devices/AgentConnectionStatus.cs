using System.Text.Json.Serialization;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Devices;

/// <summary>Agent connectivity is independent of the device's Ping state.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentConnectionState>))]
public enum AgentConnectionState { Disabled, NotRegistered, AwaitingFirstHeartbeat, Online, Offline, ClockUncertain }

/// <summary>Non-secret Agent monitoring status for an authenticated reader.</summary>
public sealed record AgentConnectionStatus(Guid DeviceId, AgentConnectionState State, DateTimeOffset? LastHeartbeatAt,
    int OfflineAfterSeconds, AgentQueueMonitoring? Queue = null, DateTimeOffset? LastCommittedBatchAt = null,
    AgentBatchTimeObservation? LastBatchTime = null,
    AgentReplayIssueObservation? LastReplayIssue = null, AgentMetricLossMonitoring? MetricLoss = null,
    AgentProcessMetrics? Process = null)
{
    public const int MinimumTimeoutSeconds = 90;
    public static int TimeoutSeconds(int heartbeatSeconds) => Math.Max(MinimumTimeoutSeconds, heartbeatSeconds * 3);

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeartbeatChanges? Changes { get; init; }

    public static AgentConnectionState Evaluate(DateTimeOffset registered, DateTimeOffset? last, int timeout, DateTimeOffset now)
    {
        DateTimeOffset basis = last ?? registered;
        return basis > now ? AgentConnectionState.ClockUncertain
            : now - basis >= TimeSpan.FromSeconds(timeout) ? AgentConnectionState.Offline
            : last is null ? AgentConnectionState.AwaitingFirstHeartbeat : AgentConnectionState.Online;
    }

    public string? RuntimeVersion { get; init; }
    public int? FailedModuleCount { get; init; }
    public bool HasVirtualization { get; init; }
}

public sealed record HeartbeatChanges(DateTimeOffset? First, DateTimeOffset? Interrupted, DateTimeOffset? Recovered,
    DateTimeOffset? PreviousRecovery);

/// <summary>Agent process resource usage from the last accepted heartbeat.</summary>
public sealed record AgentProcessMetrics(double? CpuPercent, long? WorkingSetBytes, DateTimeOffset ReceivedAt,
    IReadOnlyList<AgentModuleFailure>? ModuleFailures = null, AgentCapabilities? Capabilities = null, string? RuntimeIdentifier = null);

[JsonConverter(typeof(JsonStringEnumConverter<AgentReplayIssue>))]
public enum AgentReplayIssue { ClockUncertain = 1, TimestampAhead = 2, Expired = 3 }

/// <summary>A historical central rejection, not proof that the issue is still active.</summary>
public sealed record AgentReplayIssueObservation(AgentReplayIssue Reason, DateTimeOffset ObservedAt);

/// <summary>Historical timestamps from one committed batch; not a measurement of the current clock.</summary>
public sealed record AgentBatchTimeObservation(DateTimeOffset EnqueuedAt, DateTimeOffset ReceivedAt, bool EnqueuedAheadOfReceipt);

/// <summary>Most recent queue report received by the platform; null snapshot means the Agent could not read the queue.</summary>
public sealed record AgentQueueMonitoring(DateTimeOffset ReportedAt, AgentQueueSnapshot? Snapshot, AgentQuarantineBreakdown? Quarantine = null);

/// <summary>Latest authenticated metric-loss snapshot, not proof of complete historical accounting.</summary>
public sealed record AgentMetricLossMonitoring(DateTimeOffset ReportedAt, AgentMetricLossReport Snapshot);

public interface IAgentStatusReader
{
    Task<AgentConnectionStatus?> GetAsync(Guid deviceId, CancellationToken token);
}

public interface IAgentOverviewReader
{
    Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<Guid> deviceIds, CancellationToken token);

    Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<DeviceAgentOverview> devices, CancellationToken token) =>
        GetConnectionsAsync(devices.Select(item => item.Device.DeviceId).ToArray(), token);
}
