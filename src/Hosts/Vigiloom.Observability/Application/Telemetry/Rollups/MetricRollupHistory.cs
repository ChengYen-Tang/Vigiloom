using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Rollups;

public enum MetricRollupReadStatus { Found, NotFound, Changed, UnsupportedVersion }
public sealed record MetricRollupSeriesQuery(MetricRollupReadStatus Status, MetricRollupSeriesPage? Page);
public sealed record MetricRollupPayloadQuery(MetricRollupReadStatus Status, byte[]? Payload);

/// <summary>Lists internal window states without exposing row identifiers or telemetry payloads.</summary>
internal sealed class MetricRollupHistory(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    internal const int PageSize = 100;
    internal const int SeriesPageSize = 50;
    internal const int MaximumSeriesPage = 200;
    private static readonly MetricRollupQuality[] KnownQuality = Enum.GetValues<MetricRollupQuality>()
        .Where(flag => flag != MetricRollupQuality.None).ToArray();
    private static readonly long KnownQualityMask = KnownQuality.Aggregate(0L, (mask, flag) => mask | (long)flag);

    internal async Task<MetricRollupWindowPage> WindowsAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to,
        DateTimeOffset? before, CancellationToken token)
    {
        if (serviceId.Version != 7 || from.Offset != TimeSpan.Zero || to.Offset != TimeSpan.Zero ||
            to <= from || to - from > TimeSpan.FromDays(366) ||
            before is { } cursor && (cursor.Offset != TimeSpan.Zero || cursor < from || cursor > to))
            throw new ArgumentException("A service, UTC range up to 366 days, and in-range UTC cursor are required.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset limit = before ?? to;
        var rows = await db.MetricRollupWindows.AsNoTracking()
            .Where(x => x.ServiceId == serviceId && x.WindowStart >= from && x.WindowStart < to && x.WindowStart < limit)
            .OrderByDescending(x => x.WindowStart)
            .Select(x => new { x.WindowStart, x.InputRevision, x.ProjectedRevision, x.ProjectionVersion, x.ProjectedAt, x.IsComplete, x.RawPruned, x.Version })
            .Take(PageSize + 1).ToArrayAsync(token);
        MetricRollupWindowResponse[] items = rows.Take(PageSize).Select(x => new MetricRollupWindowResponse(x.WindowStart, x.WindowStart.AddMinutes(5),
            x.ProjectedRevision is null ? "Pending" :
            x.ProjectionVersion is < 1 or > MetricRollupMaterializer.ProjectionVersion ? "UnsupportedVersion" :
            x.ProjectedRevision != x.InputRevision ? "Stale" : x.IsComplete ? "Current" : "Incomplete",
            x.ProjectedAt, x.ProjectedRevision is not null, x.ProjectedRevision is not null && x.ProjectedRevision != x.InputRevision,
            x.IsComplete, x.ProjectionVersion is null or >= 1 and <= MetricRollupMaterializer.ProjectionVersion, x.RawPruned,
            Convert.ToBase64String(x.Version))).ToArray();
        return new(items, rows.Length > PageSize ? items[^1].WindowStart : null);
    }

    internal async Task<MetricRollupSeriesQuery> SeriesAsync(Guid serviceId, DateTimeOffset start, string version,
        int page, Guid? instanceId, CancellationToken token)
    {
        byte[]? versionBytes = ValidateSeriesQuery(serviceId, start, version, page, instanceId);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var state = await db.MetricRollupWindows.AsNoTracking().Where(x => x.ServiceId == serviceId && x.WindowStart == start)
            .Select(x => new { x.RowId, x.Version, x.ProjectionVersion }).SingleOrDefaultAsync(token);
        if (state is null) return new(MetricRollupReadStatus.NotFound, null);
        if (!state.Version.AsSpan().SequenceEqual(versionBytes)) return new(MetricRollupReadStatus.Changed, null);
        if (state.ProjectionVersion is { } projection && projection is < 1 or > MetricRollupMaterializer.ProjectionVersion)
            return new(MetricRollupReadStatus.UnsupportedVersion, null);
        IQueryable<MetricRollupSeries>? query = db.MetricRollupSeries.AsNoTracking().Where(x => x.WindowRowId == state.RowId && x.ServiceId == serviceId);
        if (instanceId is { } instance) query = query.Where(x => x.InstanceId == instance);
        var rows = await query.OrderBy(x => x.RowId).Skip((page - 1) * SeriesPageSize).Take(SeriesPageSize + 1)
            .Select(x => new { x.InstanceId, x.Mode, x.QualityFlags, x.RequiresRaw, x.ResultVersion, x.InputCount,
                x.UncompressedPayloadBytes, PayloadBytes = x.ResultPayload == null ? (int?)null : x.ResultVersion == MetricRollupStorage.CompressedVersion && x.UncompressedPayloadBytes != null ? x.UncompressedPayloadBytes : x.ResultPayload.Length }).ToArrayAsync(token);
        byte[]? current = await db.MetricRollupWindows.AsNoTracking().Where(x => x.ServiceId == serviceId && x.WindowStart == start)
            .Select(x => x.Version).SingleOrDefaultAsync(token);
        if (current is null || !current.AsSpan().SequenceEqual(versionBytes)) return new(MetricRollupReadStatus.Changed, null);
        MetricRollupSeriesResponse[] values = rows.Take(SeriesPageSize).Select(x => new MetricRollupSeriesResponse(x.InstanceId, x.Mode.ToString(), x.QualityFlags,
            DescribeQuality(x.QualityFlags), x.RequiresRaw, x.ResultVersion == MetricRollupStorage.CompressedVersion && x.UncompressedPayloadBytes != null ? MetricRollupEncoding.Version : x.ResultVersion, x.InputCount, x.PayloadBytes)).ToArray();
        return new(MetricRollupReadStatus.Found, new(version, page, rows.Length > SeriesPageSize && page < MaximumSeriesPage,
            rows.Length > SeriesPageSize && page == MaximumSeriesPage, values));
    }

    internal async Task<MetricRollupPayloadQuery> PayloadAsync(Guid serviceId, DateTimeOffset start, string version,
        int page, int position, Guid? instanceId, CancellationToken token)
    {
        byte[]? versionBytes = ValidateSeriesQuery(serviceId, start, version, page, instanceId);
        if (position is < 0 or >= SeriesPageSize) throw new ArgumentException("Invalid series position.", nameof(position));
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        var state = await db.MetricRollupWindows.AsNoTracking().Where(x => x.ServiceId == serviceId && x.WindowStart == start)
            .Select(x => new { x.RowId, x.Version, x.ProjectionVersion }).SingleOrDefaultAsync(token);
        if (state is null) return new(MetricRollupReadStatus.NotFound, null);
        if (!state.Version.AsSpan().SequenceEqual(versionBytes)) return new(MetricRollupReadStatus.Changed, null);
        if (state.ProjectionVersion is { } projection && projection is < 1 or > MetricRollupMaterializer.ProjectionVersion)
            return new(MetricRollupReadStatus.UnsupportedVersion, null);
        IQueryable<MetricRollupSeries>? query = db.MetricRollupSeries.AsNoTracking().Where(x => x.WindowRowId == state.RowId && x.ServiceId == serviceId);
        if (instanceId is { } instance) query = query.Where(x => x.InstanceId == instance);
        var item = await query.OrderBy(x => x.RowId).Skip((page - 1) * SeriesPageSize + position)
            .Select(x => new { x.ResultVersion, x.UncompressedPayloadBytes,
                ResultPayload = x.ResultVersion == MetricRollupEncoding.Version ||
                    x.ResultVersion == MetricRollupStorage.CompressedVersion && x.UncompressedPayloadBytes != null ? x.ResultPayload : null }).FirstOrDefaultAsync(token);
        byte[]? current = await db.MetricRollupWindows.AsNoTracking().Where(x => x.ServiceId == serviceId && x.WindowStart == start)
            .Select(x => x.Version).SingleOrDefaultAsync(token);
        if (current is null || !current.AsSpan().SequenceEqual(versionBytes)) return new(MetricRollupReadStatus.Changed, null);
        if (item is null) return new(MetricRollupReadStatus.NotFound, null);
        if (item.ResultVersion is not (MetricRollupEncoding.Version or MetricRollupStorage.CompressedVersion)) return new(MetricRollupReadStatus.UnsupportedVersion, null);
        if (item.ResultVersion == MetricRollupStorage.CompressedVersion && item.UncompressedPayloadBytes is null) return new(MetricRollupReadStatus.UnsupportedVersion, null);
        if (item.ResultPayload is null) return new(MetricRollupReadStatus.NotFound, null);
        return new(MetricRollupReadStatus.Found, MetricRollupStorage.Decode(item.ResultVersion, item.ResultPayload, item.UncompressedPayloadBytes));
    }

    private static byte[] ValidateSeriesQuery(Guid serviceId, DateTimeOffset start, string version, int page, Guid? instanceId)
    {
        if (serviceId.Version != 7 || start.Offset != TimeSpan.Zero || start < DateTimeOffset.UnixEpoch ||
            (start - DateTimeOffset.UnixEpoch).Ticks % TimeSpan.FromMinutes(5).Ticks != 0 ||
            page is < 1 or > MaximumSeriesPage || instanceId is { Version: not 7 } || version is null || version.Length != 12)
            throw new ArgumentException("A service, aligned UTC window, version token and valid page are required.");
        byte[]? bytes = new byte[8];
        if (!Convert.TryFromBase64String(version, bytes, out int count) || count != bytes.Length)
            throw new ArgumentException("Invalid window version token.", nameof(version));
        return bytes;
    }

    private static string[] DescribeQuality(long value)
    {
        List<string> reasons = KnownQuality.Where(flag => (value & (long)flag) != 0).Select(flag => flag.ToString()).ToList();
        if ((value & ~KnownQualityMask) != 0) reasons.Add("Unknown");
        return reasons.ToArray();
    }
}
