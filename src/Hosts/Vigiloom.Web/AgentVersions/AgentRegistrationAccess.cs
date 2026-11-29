namespace Vigiloom.Web.AgentVersions;

internal enum AgentIdentityStatus { Success, Invalid, Conflict, NotFound }
internal sealed record EnrollmentIssue(AgentIdentityStatus Status, string? Secret = null, DateTimeOffset? ExpiresAt = null);
internal sealed record EnrollmentResult(AgentIdentityStatus Status, Guid? AgentId = null);
internal sealed record AgentPrincipal(Guid AgentId, Guid DeviceId, long DeviceGeneration);
internal sealed record AgentSummary(Guid Id, long DeviceGeneration, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);
internal sealed record EnrollmentSummary(Guid Id, long DeviceGeneration, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, bool Consumed);
internal sealed record DeviceAgents(IReadOnlyList<AgentSummary> Agents, IReadOnlyList<EnrollmentSummary> Enrollments, long? CurrentGeneration);
internal interface IAgentRegistration
{
    Task<DeviceAgents?> GetDeviceAgentsAsync(Guid deviceId, CancellationToken token);
    Task<EnrollmentIssue> IssueAsync(Guid deviceId, Guid actorId, CancellationToken token);
    Task<AgentIdentityStatus> RevokeAsync(Guid agentId, Guid actorId, CancellationToken token);
    Task<AgentIdentityStatus> RevokeEnrollmentAsync(Guid enrollmentId, Guid actorId, CancellationToken token);
}
internal interface IMachineAgentIdentity
{
    Task<EnrollmentResult> RedeemAsync(string? enrollmentSecret, byte[]? machineVerifier, CancellationToken token);
    Task<EnrollmentResult> RecoverAsync(string? enrollmentSecret, string? machineProof, CancellationToken token);
    Task<AgentPrincipal?> AuthenticateAsync(string? credential, CancellationToken token);
    Task<AgentIdentityStatus> BeginRotationAsync(string? credential, byte[]? newVerifier, CancellationToken token);
    Task<AgentIdentityStatus> FinishRotationAsync(string? credential, CancellationToken token);
}
internal interface IDeviceInventoryAgent
{
    Task<(bool Exists, Guid? AgentId)> ResolveAsync(Guid deviceId, CancellationToken token);
}
