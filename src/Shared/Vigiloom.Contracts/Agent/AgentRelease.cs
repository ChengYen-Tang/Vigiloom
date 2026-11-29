namespace Vigiloom.Contracts.Agent;

public sealed record AgentReleaseAsset(string RuntimeIdentifier, long Size, string Sha256);
public sealed record AgentRelease(string Version, bool Preview, DateTimeOffset? PublishedAt, IReadOnlyList<AgentReleaseAsset> Assets);
public sealed record AgentReleasePage(IReadOnlyList<AgentRelease> Items, int Page, bool HasMore);
