namespace Vigiloom.Contracts.Services;

public sealed record PublicHealthOverview(ServiceHealthStatus Status, DateTimeOffset? LastEvaluatedAt, bool CollectionStopped, bool SourceRevoked);
