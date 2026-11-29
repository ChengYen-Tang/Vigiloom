namespace Vigiloom.BuildingBlocks.Operations;

public interface IBackgroundHistorySource
{
    Task<BackgroundHistoryResult> CountAsync(DateTimeOffset cutoff, IReadOnlyCollection<string> excludedDatabases, CancellationToken token);
    Task<BackgroundHistoryResult> DeleteBatchAsync(DateTimeOffset cutoff, int batchSize, IReadOnlyCollection<string> excludedDatabases, CancellationToken token);
}
