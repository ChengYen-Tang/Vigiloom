namespace Vigiloom.Contracts.Agent;

public interface IAgentInboxSettings
{
    Task<AgentInboxSettingsSnapshot> GetAsync(CancellationToken token);
    Task<bool> ActivateCleanupAsync(string version, Guid actor, CancellationToken token);
    Task<AgentInboxSettingsPreview?> PreviewAsync(int replaySeconds, int retentionDays, string version, Guid actor, CancellationToken token);
    Task<bool> UpdateAsync(int replaySeconds, int retentionDays, string version, string? confirmationToken, Guid actor, CancellationToken token);
}

public interface IAgentReplayPolicy
{
    Task<AgentReplayPolicyView> GetAsync(CancellationToken token);
    Task<AgentReplayPolicyView?> TransitionAsync(AgentReplayPhase target, string version, Guid actor, CancellationToken token);
}
