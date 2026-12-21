using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Telemetry.Rollups;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Conservatively summarizes one current window of received HTTP histograms.</summary>
public sealed class ServiceHttpMetricsReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private const int MaximumSeries = 200;
    private const int MaximumPayloadBytes = 4 * 1024 * 1024;
    private const int MaximumHistoricalScanBytes = MetricRollupStorage.MaximumPayloadBytes;
    private const int MaximumHistoricalScanSeries = 10_000;
    private const long HarmlessQuality = (long)(MetricRollupQuality.StatisticsUnverified | MetricRollupQuality.ExemplarsRequireRaw);
    private static readonly byte[] HttpDurationName = System.Text.Encoding.Unicode.GetBytes("http.server.request.duration");
    internal static readonly SemaphoreSlim ReadGate = new(2, 2);

    public async Task<ServiceHttpMetrics> ReadAsync(Guid serviceId, CancellationToken token)
    {
        if (serviceId.Version != 7) throw new ArgumentException("Invalid service.", nameof(serviceId));
        if (!await ReadGate.WaitAsync(0, token)) return Unavailable("Busy");
        try { return await ReadCoreAsync(serviceId, token); }
        finally { ReadGate.Release(); }
    }

    private async Task<ServiceHttpMetrics> ReadCoreAsync(Guid serviceId, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset cutoff = (await DiscoveryTransaction.NowAsync(db, token)).AddMinutes(-5);
        MetricRollupWindow? window = await db.MetricRollupWindows.AsNoTracking().Where(x => x.ServiceId == serviceId && x.WindowStart <= cutoff)
            .OrderByDescending(x => x.WindowStart).FirstOrDefaultAsync(token);
        if (window is null) return Unavailable("NoData");
        SeriesOwner? service = await db.Services.AsNoTracking().Where(x => x.Id == serviceId).Select(x => new SeriesOwner(x.MetricSeriesScope, x.MetricRetainedAfter)).SingleOrDefaultAsync(token);
        if (service is null || service.MetricRetainedAfter > window.WindowStart) return Unavailable("Incomplete");
        Guid sourceId = service.MetricSeriesScope;
        IAsyncEnumerable<MetricRollupSeries> series;
        if (!window.RawPruned)
        {
            ulong ticks = (ulong)(window.WindowStart - DateTimeOffset.UnixEpoch).Ticks;
            if (ticks > ulong.MaxValue / 100 || !MetricWindow.TryForSample(ticks * 100, out MetricWindow metricWindow))
                return Unavailable("Incomplete");
            MetricWindowInputs.Result raw = await MetricWindowInputs.ReadAsync(db, serviceId, metricWindow, token, maxPoints: 1000, maxBytes: MaximumPayloadBytes, metricName: HttpDurationName);
            if (raw.CapacityExceeded) return Unavailable("Incomplete");
            MetricWindowGrouping.Result grouped = MetricWindowGrouping.Group(sourceId, serviceId, metricWindow, raw.Points);
            if (grouped.RequiresRaw) return Unavailable("Incomplete");
            MetricWindowGrouping.Series[] relevant = grouped.Series.Where(x => x.Metadata.Name == "http.server.request.duration").ToArray();
            if (relevant.Length > MaximumSeries) return Unavailable("Incomplete");
            MetricRollupSeries?[] results = relevant.Select(x => MetricRollupEncoding.Encode(x, metricWindow)).ToArray();
            if (results.Any(x => x?.ResultPayload is null)) return Unavailable("Incomplete");
            series = results.Select(x => x!).ToAsyncEnumerable();
        }
        else
        {
            if (window.ProjectedRevision != window.InputRevision || window.ProjectionVersion != MetricRollupMaterializer.ProjectionVersion || !window.IsComplete)
                return Unavailable("Incomplete");
            series = db.MetricRollupSeries.AsNoTracking().Where(x => x.WindowRowId == window.RowId)
                .Take(MaximumHistoricalScanSeries + 1)
                .Select(x => new MetricRollupSeries { InstanceId = x.InstanceId, Mode = x.Mode, QualityFlags = x.QualityFlags,
                    ResultVersion = x.ResultVersion, ResultPayload = x.ResultPayload, UncompressedPayloadBytes = x.UncompressedPayloadBytes,
                    IdentityHash = Array.Empty<byte>(), IdentityBytes = Array.Empty<byte>() })
                .AsAsyncEnumerable();
        }

        long count = 0, errors = 0;
        double sum = 0;
        bool found = false, errorsKnown = true;
        ulong? commonFrom = null, commonTo = null;
        string? scopeIdentity = null;
        Dictionary<Guid, (ByteString Identity, string Keys)>? instanceProfiles = new();
        Dictionary<Guid, (ulong From, ulong To)>? instancePeriods = new();
        HashSet<(Guid Instance, string Attributes)>? observedDimensions = new();
        int scannedSeries = 0;
        long scannedBytes = 0L;
        int relevantSeries = 0;
        long relevantBytes = 0L;
        try
        {
            await foreach (MetricRollupSeries? row in series.WithCancellation(token))
            {
                if (row.ResultVersion is not (MetricRollupEncoding.Version or MetricRollupStorage.CompressedVersion) || row.ResultPayload is null) return Unavailable("Incomplete");
                int? size = row.ResultVersion == MetricRollupStorage.CompressedVersion ? row.UncompressedPayloadBytes : row.ResultPayload.Length;
                if (size is null or <= 0 or > MaximumPayloadBytes) return Unavailable("Incomplete");
                if (window.RawPruned && (++scannedSeries > MaximumHistoricalScanSeries ||
                    (scannedBytes += Math.Max(size.Value, row.ResultPayload.Length)) > MaximumHistoricalScanBytes)) return Unavailable("Incomplete");
                ResourceMetrics? resource = ResourceMetrics.Parser.ParseFrom(MetricRollupStorage.Decode(row.ResultVersion, row.ResultPayload, row.UncompressedPayloadBytes));
                bool relevant = false;
                foreach (ScopeMetrics? scope in resource.ScopeMetrics)
                foreach (Metric? metric in scope.Metrics)
                {
                    if (metric.Name != "http.server.request.duration") continue;
                    if (!relevant)
                    {
                        if (++relevantSeries > MaximumSeries || (relevantBytes += size.Value) > MaximumPayloadBytes) return Unavailable("Incomplete");
                        relevant = true;
                    }
                    found = true;
                    if (metric.Unit != "s" || row.InstanceId is null || metric.DataCase != Metric.DataOneofCase.Histogram ||
                        (row.QualityFlags & ~HarmlessQuality) != 0) return Unavailable("Incomplete");
                    if (string.IsNullOrWhiteSpace(scope.Scope?.Name)) return Unavailable("AmbiguousSource");
                    string currentScope = $"{scope.Scope?.Name}\0{scope.Scope?.Version}";
                    if (scopeIdentity is not null && scopeIdentity != currentScope) return Unavailable("AmbiguousSource");
                    scopeIdentity = currentScope;
                    Google.Protobuf.Collections.RepeatedField<HistogramDataPoint> points = metric.Histogram.DataPoints;
                    HistogramDataPoint first, last;
                    if (row.Mode == MetricRollupMode.DeltaHistogram && points.Count == 1 &&
                        metric.Histogram.AggregationTemporality == AggregationTemporality.Delta)
                    {
                        ulong windowStart = checked((ulong)window.WindowStart.ToUnixTimeMilliseconds() * 1_000_000);
                        ulong windowEnd = checked((ulong)window.WindowStart.AddMinutes(5).ToUnixTimeMilliseconds() * 1_000_000);
                        if (points[0].StartTimeUnixNano != windowStart || points[0].TimeUnixNano != windowEnd)
                            return Unavailable("Incomplete");
                        first = new HistogramDataPoint { TimeUnixNano = points[0].StartTimeUnixNano, Count = 0, Sum = 0 };
                        last = points[0];
                    }
                    else if (row.Mode == MetricRollupMode.CumulativeHistogramSnapshots && points.Count == 2 &&
                        metric.Histogram.AggregationTemporality == AggregationTemporality.Cumulative &&
                        points[0].StartTimeUnixNano != 0 && points[0].StartTimeUnixNano == points[1].StartTimeUnixNano)
                    { first = points[0]; last = points[1]; }
                    else return Unavailable("Incomplete");
                    KeyValue[] attributes = last.Attributes.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
                    if (attributes.Any(x => x.Value is null) || attributes.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != attributes.Length)
                        return Unavailable("AmbiguousSource");
                    string keys = string.Join("\0", attributes.Where(x => x.Key is not ("error.type" or "http.response.status_code" or "http.route" or "aspnetcore.request.is_unhandled" or "network.protocol.version"))
                        .Select(x => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(x.Key))));
                    string? values = string.Join("\0", attributes.Select(x => Convert.ToBase64String(x.ToByteArray())));
                    Guid instance = row.InstanceId.Value;
                    Metric? metricMetadata = metric.Clone();
                    metricMetadata.Histogram.DataPoints.Clear();
                    if (resource.Resource is null || !MetricSeriesIdentity.TryCreate(sourceId, serviceId, instance, resource.Resource,
                        scope.Scope, resource.SchemaUrl, scope.SchemaUrl, metricMetadata, [], out MetricSeriesIdentity? identity) || identity is null)
                        return Unavailable("AmbiguousSource");
                    (ByteString Encoded, string keys) profile = (identity.Encoded, keys);
                    if (instanceProfiles.TryGetValue(instance, out (ByteString Identity, string Keys) existing) && existing != profile) return Unavailable("AmbiguousSource");
                    instanceProfiles[instance] = profile;
                    if (!observedDimensions.Add((instance, values))) return Unavailable("AmbiguousSource");
                    if (first.TimeUnixNano >= last.TimeUnixNano || !first.HasSum || !last.HasSum ||
                        !double.IsFinite(first.Sum) || !double.IsFinite(last.Sum) || first.Sum < 0 || last.Sum < first.Sum || last.Count < first.Count)
                        return Unavailable("Incomplete");
                    (ulong From, ulong To) period = (From: first.TimeUnixNano, To: last.TimeUnixNano);
                    if (instancePeriods.TryGetValue(instance, out (ulong From, ulong To) existingPeriod) && existingPeriod != period)
                        return Unavailable("Incomplete");
                    instancePeriods[instance] = period;
                    commonFrom = commonFrom is null ? period.From : Math.Min(commonFrom.Value, period.From);
                    commonTo = commonTo is null ? period.To : Math.Max(commonTo.Value, period.To);
                    long difference = checked((long)(last.Count - first.Count));
                    if (difference == 0 && last.Sum != first.Sum) return Unavailable("Incomplete");
                    count = checked(count + difference);
                    sum += last.Sum - first.Sum;
                    if (!double.IsFinite(sum)) return Unavailable("Incomplete");
                    bool? error = IsError(last.Attributes);
                    if (error is null) errorsKnown = false;
                    else if (error.Value) errors = checked(errors + difference);
                }
            }
            byte[]? version = await db.MetricRollupWindows.AsNoTracking().Where(x => x.RowId == window.RowId).Select(x => x.Version).SingleOrDefaultAsync(token);
            if (version is null || !version.AsSpan().SequenceEqual(window.Version)) return Unavailable("Changed");
            if (!found) return Unavailable("NoData");
            DateTimeOffset from = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(commonFrom!.Value / 1_000_000)));
            DateTimeOffset to = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(commonTo!.Value / 1_000_000)));
            if (sum > double.MaxValue / 1000) return Unavailable("Incomplete");
            return new("Available", from, to, count, count > 0 ? sum * 1000 / count : null,
                count > 0 && errorsKnown ? (double)errors / count : null);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidDataException or OverflowException or ArgumentOutOfRangeException)
        { return Unavailable("Incomplete"); }
    }

    internal static bool? IsError(IEnumerable<KeyValue> attributes)
    {
        long? status = null;
        bool error = false;
        foreach (KeyValue? item in attributes)
        {
            if (item.Key == "http.response.status_code" && item.Value?.ValueCase == AnyValue.ValueOneofCase.IntValue) status = item.Value.IntValue;
            if (item.Key == "error.type" && item.Value?.ValueCase == AnyValue.ValueOneofCase.StringValue && !string.IsNullOrEmpty(item.Value.StringValue)) error = true;
        }
        if (error || status is >= 500 and <= 599) return true;
        return status is >= 100 and <= 499 ? false : null;
    }

    private static ServiceHttpMetrics Unavailable(string state) => new(state, null, null, null, null, null);

    private sealed record SeriesOwner(Guid MetricSeriesScope, DateTimeOffset? MetricRetainedAfter);
}
