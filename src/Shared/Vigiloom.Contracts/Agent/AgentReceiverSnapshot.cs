namespace Vigiloom.Contracts.Agent;

public sealed record AgentReceiverSnapshot(DateTimeOffset? LastCommittedBatchAt);
public interface IAgentReceiverMonitoring
{
    Task<DateTimeOffset?> LastCommittedBatchAsync(CancellationToken token);
}

/// <summary>Only reports committed receipts; no traffic is an unknown observation.</summary>
