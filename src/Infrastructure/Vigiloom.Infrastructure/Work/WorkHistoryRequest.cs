namespace Vigiloom.Infrastructure.Work;

public sealed record WorkHistoryRequest(DateTimeOffset Cutoff, IReadOnlyCollection<string> ExcludedDatabases, int BatchSize = 0);
