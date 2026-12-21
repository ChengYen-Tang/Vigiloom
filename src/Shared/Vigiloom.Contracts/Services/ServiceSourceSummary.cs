namespace Vigiloom.Contracts.Services;

public sealed record ServiceSourceSummary(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt, string Version, bool IsSelf = false, bool InUse = false);
public sealed record ServiceSourceRequest(string Name);
public sealed record SourceCreated(Guid SourceId);
