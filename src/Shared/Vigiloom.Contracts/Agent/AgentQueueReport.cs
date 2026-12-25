using System.Text.Json.Serialization;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Contracts.Agent;

/// <summary>Current non-secret queue pressure. A null snapshot means it could not be read.</summary>
public sealed record AgentHeartbeatReport([property: JsonRequired] int Version, [property: JsonRequired] Guid Epoch, [property: JsonRequired] long Sequence,
    [property: JsonRequired] AgentQueueSnapshot? Queue,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentConfigurationReport? Configuration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentQuarantineBreakdown? Quarantine = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentQueueCapacityReport? CapacityConfiguration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentMetricLossReport? MetricLoss = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentLogStatusReport? LogStatus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventorySettingsReport? InventoryConfiguration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntegritySettingsReport? IntegrityConfiguration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BaselineSettingsReport? BaselineConfiguration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentRuntimeReport? Runtime = null)
{
    // Bound the payload, including per-source status, independently of the source count.
    public const int MaximumBytes = 512 * 1024;

    public bool IsValid() => Version == 1 && Epoch.Version == 7 && Sequence >= 1 &&
        (Queue is null || Queue.IsValid()) && (Configuration is null || Configuration.IsValid()) &&
        (Quarantine is null || Queue is not null && Quarantine.IsValid(Queue.QuarantinedBatches)) && (MetricLoss is null || MetricLoss.IsValid()) &&
        (LogStatus is null || LogStatus.IsValid()) && (InventoryConfiguration is null || InventoryConfiguration.IsValid()) &&
        (IntegrityConfiguration is null || IntegrityConfiguration.IsValid()) && (BaselineConfiguration is null || BaselineConfiguration.IsValid()) &&
        (Runtime is null || Runtime.IsValid()) &&
        (CapacityConfiguration is null || CapacityConfiguration.IsValid() &&
            (CapacityConfiguration.Applied is null || Queue is not null &&
                Queue.CapacityBytes == CapacityConfiguration.Applied.Capacity.PayloadBytes &&
                Queue.CapacityBatches == CapacityConfiguration.Applied.Capacity.BatchCount));
}

/// <summary>The currently running Agent, not a confirmation that a specific update succeeded.</summary>
public sealed record AgentRuntimeReport([property: JsonRequired] string Version, [property: JsonRequired] string RuntimeIdentifier,
    double? CpuPercent = null, long? WorkingSetBytes = null, IReadOnlyList<AgentModuleFailure>? ModuleFailures = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentCapabilities? Capabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentCpuFeatures? CpuFeatures = null)
{
    public bool IsValid() => !string.IsNullOrWhiteSpace(Version) && Version.Length <= 128 && !TextValidation.ContainsControl(Version) &&
        AgentPlatform.IsValid(RuntimeIdentifier) &&
        (CpuFeatures is null || (CpuFeatures.Value & ~AgentCpuFeatures.Standard) == 0) &&
        (CpuPercent is null || double.IsFinite(CpuPercent.Value) && CpuPercent >= 0) &&
        (WorkingSetBytes is null || WorkingSetBytes >= 0) &&
        (Capabilities is null || Capabilities.IsValid()) &&
        (ModuleFailures is null || ModuleFailures.Count <= 5 && ModuleFailures.All(x => x is not null && x.IsValid()) &&
            ModuleFailures.Select(x => x.Module).Distinct().Count() == ModuleFailures.Count);
}

/// <summary>Applied switches and modules that actually completed a collection or executable check.</summary>
public sealed record AgentCapabilities([property: JsonRequired] AgentFeatures Enabled, [property: JsonRequired] AgentFeatures Ready)
{
    public bool IsValid() => (Enabled & ~AgentFeatures.All) == 0 && (Ready & ~Enabled) == 0;
}

public enum AgentModule { Metrics = 1, Logs = 2, Inventory = 3, Integrity = 4, Baseline = 5 }

/// <summary>A recent collection failure during the current Agent process, not its current health.</summary>
public sealed record AgentModuleFailure(AgentModule Module, DateTimeOffset OccurredAt)
{
    public bool IsValid() => Enum.IsDefined(Module) && OccurredAt != default && OccurredAt.Offset == TimeSpan.Zero;
}

/// <summary>The baseline policy actually observed by the worker and its most recent sync failure.</summary>
public sealed record BaselineSettingsReport([property: JsonRequired] string? AppliedRevision,
    [property: JsonRequired] DateTimeOffset? AppliedAt, [property: JsonRequired] DateTimeOffset? LastSyncedAt,
    [property: JsonRequired] AgentConfigurationFailure? Failure)
{
    public bool IsValid() => (Failure is null || Enum.IsDefined(Failure.Value)) && (LastSyncedAt is null || LastSyncedAt != default && LastSyncedAt.Value.Offset == TimeSpan.Zero) &&
        (AppliedRevision is null ? AppliedAt is null : AppliedRevision.Length == 64 &&
            AppliedRevision.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            AppliedAt is { } time && time != default && time.Offset == TimeSpan.Zero);
}

/// <summary>The integrity policy revision observed by the worker, without transmitting monitored paths.</summary>
public sealed record IntegritySettingsReport([property: JsonRequired] string? AppliedRevision,
    [property: JsonRequired] long? AppliedGeneration, [property: JsonRequired] DateTimeOffset? AppliedAt,
    [property: JsonRequired] AgentConfigurationFailure? Failure)
{
    public bool IsValid() => (Failure is null || Enum.IsDefined(Failure.Value)) &&
        (AppliedRevision is null ? AppliedGeneration is null && AppliedAt is null :
            AppliedRevision.Length == 64 && AppliedRevision.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            AppliedGeneration >= 0 && AppliedAt is { } time && time != default && time.Offset == TimeSpan.Zero);
}

/// <summary>The inventory policy observed by the worker; saving is not itself application.</summary>
public sealed record InventorySettingsReport([property: JsonRequired] InventorySettingsSnapshot? Applied,
    [property: JsonRequired] DateTimeOffset? AppliedAt, [property: JsonRequired] AgentConfigurationFailure? Failure)
{
    public bool IsValid() => (Failure is null || Enum.IsDefined(Failure.Value)) &&
        (Applied is null ? AppliedAt is null : Applied.IsValid() && AppliedAt is { } time && time != default && time.Offset == TimeSpan.Zero);
}

/// <summary>Cumulative confirmed losses since ledger creation; unknown completeness is separate from the count.</summary>
public sealed record AgentMetricLossReport([property: JsonRequired] Guid LedgerId, [property: JsonRequired] DateTimeOffset StartedAt,
    [property: JsonRequired] long Batches, [property: JsonRequired] long Records, [property: JsonRequired] bool CompletenessUnknown)
{
    public bool IsValid() => LedgerId.Version == 7 && StartedAt != default && StartedAt.Offset == TimeSpan.Zero &&
        Batches >= 0 && Records >= Batches;
}

/// <summary>Applied state of the independently versioned queue capacity group.</summary>
public sealed record AgentQueueCapacityReport([property: JsonRequired] AgentQueueCapacitySnapshot? Applied,
    [property: JsonRequired] DateTimeOffset? AppliedAt, [property: JsonRequired] AgentConfigurationFailure? Failure)
{
    public bool IsValid() => (Failure is null || Enum.IsDefined(Failure.Value)) &&
        (Applied is null ? AppliedAt is null : Applied.IsValid() && AppliedAt is not null);
}

/// <summary>Counts of retained batches by fixed rejection reason, not discarded or lost data.</summary>
public sealed record AgentQuarantineBreakdown([property: JsonRequired] long InvalidLocalBatch, [property: JsonRequired] long BadRequest,
    [property: JsonRequired] long Conflict, [property: JsonRequired] long PayloadTooLarge,
    [property: JsonRequired] long UnsupportedMediaType, [property: JsonRequired] long Expired, [property: JsonRequired] long Other)
{
    public bool IsValid(long total)
    {
        if (total < 0) return false;
        foreach (long value in (ReadOnlySpan<long>)[InvalidLocalBatch, BadRequest, Conflict, PayloadTooLarge, UnsupportedMediaType, Expired, Other])
        {
            if (value < 0 || value > total) return false;
            total -= value;
        }
        return total == 0;
    }
}

/// <summary>Agent-observed transport settings status; null applied fields mean no remote settings have been applied.</summary>
public sealed record AgentConfigurationReport(
    [property: JsonRequired] AgentSettingsSnapshot? Applied,
    [property: JsonRequired] DateTimeOffset? AppliedAt,
    [property: JsonRequired] AgentConfigurationFailure? Failure)
{
    public bool IsValid()
    {
        if (Failure is { } failure && !Enum.IsDefined(failure)) return false;
        if (Applied is null) return AppliedAt is null;
        return Applied.IsValid() && AppliedAt is not null;
    }
}

public enum AgentConfigurationFailure { Unavailable = 1, Invalid = 2, Unauthorized = 3, LocalStorage = 4, Conflict = 5 }

/// <summary>Current queue-report session for a registered Agent.</summary>
public sealed record AgentQueueSession(Guid? Epoch);

/// <summary>Atomically replace an observed queue-report session with an idempotent new session ID.</summary>
public sealed record AgentQueueSessionRequest([property: JsonRequired] Guid? ExpectedEpoch, [property: JsonRequired] Guid Epoch);

/// <summary>Logical payload capacity and counts, including retained quarantined batches.</summary>
public sealed record AgentQueueSnapshot(
    [property: JsonRequired] long TotalBytes,
    [property: JsonRequired] long TotalBatches,
    [property: JsonRequired] long QuarantinedBatches,
    [property: JsonRequired] long CapacityBytes,
    [property: JsonRequired] int CapacityBatches)
{
    public bool IsValid() => TotalBytes >= 0 && TotalBatches >= 0 && QuarantinedBatches >= 0 &&
        QuarantinedBatches <= TotalBatches && CapacityBytes > 0 && CapacityBatches > 0;
}
