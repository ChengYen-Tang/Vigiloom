using Vigiloom.Contracts.Agent;
using System.Text.Json.Serialization;

namespace Vigiloom.Contracts.Operations;

/// <summary>A validated Agent's host logs, forwarded by the host monitoring service.</summary>
public sealed record HostLogSubmission(Guid AgentId, Guid DeviceId, long DeviceGeneration, AgentLogBatch Batch);

/// <summary>Identifies committed host events required by an internal consumer.</summary>
public sealed record HostLogReadRequest(Guid AgentId, IReadOnlyCollection<Guid> MessageIds)
{
    public const int IdentityPageSize = 1000;
}

public enum LogReceiptStatus { Accepted, Invalid, Conflict, BatchTooLarge = 4, Busy = 5 }

/// <summary>The result of saving a Log submission.</summary>
public sealed record LogReceipt([property: JsonRequired] LogReceiptStatus Status);
