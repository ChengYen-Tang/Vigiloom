namespace Vigiloom.Contracts.Network;

/// <summary>One historical target and measurement location; null target denotes legacy samples.</summary>
public sealed record PingHistoryOption(string? Target, string Location, string? AdapterId = null);
public sealed record PingHistoryQuery(Guid DeviceId, DateTimeOffset From, DateTimeOffset To, string? Target, string Location, int Page = 1, bool Descending = true, string? AdapterId = null);
public sealed record PingHistorySample(DateTimeOffset OccurredAt, DateTimeOffset ReceivedAt, PingOutcome? Outcome, bool Succeeded, double? LatencyMilliseconds, string? ResolvedAddress, string? Target = null);
public sealed record PingHistoryBucket(DateTimeOffset Start, long Attempts, long Successes, long Timeouts, long Unreachable,
    long DnsErrors, long PermissionDenied, long MonitorErrors, long UnknownFailures, double? AverageMilliseconds, double? MinimumMilliseconds, double? MaximumMilliseconds, bool LatencyOverflow, DateTimeOffset LastOccurredAt);
public sealed record PingHistoryPage(IReadOnlyList<PingHistoryOption> Options, bool OptionsTruncated, IReadOnlyList<PingHistorySample> Items,
    int Page, int PageSize, long Total, IReadOnlyList<PingHistoryBucket> Buckets, bool RollupsPending, DateTimeOffset? LastObservedAt,
    int RawRetentionDays = 30, int RollupRetentionDays = 365);

public interface IPingHistoryClient
{
    Task<PingHistoryPage?> QueryAsync(PingHistoryQuery query, CancellationToken token);
}

public static class PingHistoryValidation
{
    public static bool Valid(PingHistoryQuery q) => q.DeviceId.Version == 7 && q.From.Offset == TimeSpan.Zero && q.To.Offset == TimeSpan.Zero &&
        q.To > q.From && q.To - q.From <= TimeSpan.FromDays(7) &&
        q.From.Ticks % TimeSpan.FromMinutes(5).Ticks == 0 && q.To.Ticks % TimeSpan.FromMinutes(5).Ticks == 0 &&
        q.Page is >= 1 and <= 10000 && q.Target?.Length is not > 253 &&
        (q.AdapterId is null || q.AdapterId.Length is > 0 and <= 256 && q.Target is null) && !string.IsNullOrWhiteSpace(q.Location) && q.Location.Length <= 256;
}
