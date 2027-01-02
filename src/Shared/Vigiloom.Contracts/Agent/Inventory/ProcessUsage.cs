using System.Text.Json.Serialization;

namespace Vigiloom.Contracts.Agent.Inventory;

/// <summary>Latest sample only. CPU is relative to one logical processor. Missing rates are unknown.</summary>
public sealed record ProcessUsage(
    [property: JsonRequired] DateTimeOffset SampledAt,
    [property: JsonRequired] long WorkingSetBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CpuPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DiskReadBytesPerSecond = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DiskWriteBytesPerSecond = null)
{
    internal bool ValidFor(DateTimeOffset? startedAt, DateTimeOffset observedAt) =>
        SampledAt.Offset == TimeSpan.Zero && SampledAt >= startedAt && SampledAt <= observedAt && WorkingSetBytes >= 0 &&
        ValidRate(CpuPercent) && ValidRate(DiskReadBytesPerSecond) && ValidRate(DiskWriteBytesPerSecond);

    private static bool ValidRate(double? value) => value is null or (>= 0 and <= double.MaxValue);
}
