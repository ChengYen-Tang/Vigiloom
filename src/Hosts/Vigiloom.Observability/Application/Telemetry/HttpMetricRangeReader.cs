using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Reads retained raw HTTP histogram samples for a selected time range.</summary>
internal sealed class HttpMetricRangeReader(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    internal async Task<ServiceHttpMetrics> ReadAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        if (!await ServiceHttpMetricsReader.ReadGate.WaitAsync(0, token)) return Empty("Busy");
        try { return await ReadCoreAsync(serviceId, from, to, token); }
        finally { ServiceHttpMetricsReader.ReadGate.Release(); }
    }

    private async Task<ServiceHttpMetrics> ReadCoreAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        if (serviceId.Version != 7 || from.Offset != TimeSpan.Zero || to.Offset != TimeSpan.Zero || from >= to)
            throw new ArgumentException("Invalid HTTP metric range.");
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        SeriesOwner? source = await db.Services.AsNoTracking().Where(x => x.Id == serviceId)
            .Select(x => new SeriesOwner(x.MetricSeriesScope, x.MetricRetainedAfter)).SingleOrDefaultAsync(token);
        if (source is null || source.MetricRetainedAfter > from) return Empty("Incomplete");
        // A delta point can end after the requested range while starting inside it.
        // Start is encoded in the protobuf, so include later windows in the revision fence.
        DateTimeOffset fenceEnd = DateTimeOffset.MaxValue.AddDays(-1);
        WindowVersion[] before = await WindowVersionsAsync(db, serviceId, from, fenceEnd, token);
        // Pruning is allowed only after every series has a complete projection.
        // Such delta projections cannot cross a five-minute window boundary.
        if (before.Any(x => x.RawPruned && x.Start > to && (!x.IsComplete ||
            x.ProjectedRevision != x.InputRevision || x.ProjectionVersion != MetricRollupMaterializer.ProjectionVersion)))
            return Empty("Incomplete");
        WindowVersion[] pruned = before.Where(x => x.RawPruned && x.Start <= to && x.Start.AddMinutes(5) >= from).ToArray();
        if (pruned.Any(x => !x.IsComplete || x.ProjectedRevision != x.InputRevision ||
            x.ProjectionVersion != MetricRollupMaterializer.ProjectionVersion)) return Empty("Incomplete");
        byte[] name = System.Text.Encoding.Unicode.GetBytes("http.server.request.duration");
        Dictionary<ByteString, Series>? groups = new();
        Dictionary<Guid, (ByteString Identity, string Keys)>? profiles = new();
        Dictionary<(Guid Instance, string Attributes), bool>? routeProfiles = new();
        string? scopeIdentity = null;
        ServiceHttpMetrics? Accumulate(MetricPoint point)
        {
            Metric? metric = Metric.Parser.ParseFrom(point.Context.MetricPayload);
            if (metric.Name != "http.server.request.duration") return null;
            if (point.InstanceId is null) return Empty("AmbiguousSource");
            HistogramDataPoint? histogram = HistogramDataPoint.Parser.ParseFrom(point.PointPayload);
            ulong fromNano = checked((ulong)(from - DateTimeOffset.UnixEpoch).Ticks * 100);
            ulong toNano = checked((ulong)(to - DateTimeOffset.UnixEpoch).Ticks * 100);
            if (metric.Histogram?.AggregationTemporality == AggregationTemporality.Delta && histogram.TimeUnixNano == fromNano)
                return null;
            Resource? resource = Resource.Parser.ParseFrom(point.Context.ResourcePayload);
            InstrumentationScope? scope = point.Context.ScopePayload.Length == 0 ? null : InstrumentationScope.Parser.ParseFrom(point.Context.ScopePayload);
            if (metric.Unit != "s" || metric.Histogram is null || scope is null || string.IsNullOrWhiteSpace(scope.Name) || histogram.Flags != 0 ||
                !histogram.HasSum || !HistogramValidation.Valid(histogram, out _) || histogram.Attributes.Any(x => x.Value is null) ||
                histogram.Attributes.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != histogram.Attributes.Count ||
                !MetricSeriesIdentity.TryCreate(source.MetricSeriesScope, serviceId, point.InstanceId, resource, scope,
                    point.Context.ResourceSchemaUrl, point.Context.ScopeSchemaUrl, metric, histogram.Attributes, out MetricSeriesIdentity? identity) || identity is null)
                return Empty("Incomplete");
            string scopeKey = $"{scope.Name}\0{scope.Version}";
            if (scopeIdentity is not null && scopeIdentity != scopeKey) return Empty("AmbiguousSource");
            scopeIdentity = scopeKey;
            Metric? metadata = metric.Clone();
            metadata.Histogram.DataPoints.Clear();
            if (!MetricSeriesIdentity.TryCreate(source.MetricSeriesScope, serviceId, point.InstanceId, resource, scope,
                    point.Context.ResourceSchemaUrl, point.Context.ScopeSchemaUrl, metadata, [], out MetricSeriesIdentity? profileIdentity) || profileIdentity is null)
                return Empty("AmbiguousSource");
            string dimensions = string.Join("\0", histogram.Attributes.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Where(x => x.Key is not ("error.type" or "http.response.status_code" or "http.route" or "aspnetcore.request.is_unhandled" or "network.protocol.version"))
                .Select(x => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(x.Key))));
            (ByteString Encoded, string dimensions) profile = (profileIdentity.Encoded, dimensions);
            if (profiles.TryGetValue(point.InstanceId.Value, out (ByteString Identity, string Keys) existing) && existing != profile) return Empty("AmbiguousSource");
            profiles[point.InstanceId.Value] = profile;
            bool hasRoute = histogram.Attributes.Any(x => x.Key == "http.route");
            string withoutRoute = string.Join("\0", histogram.Attributes.Where(x => x.Key != "http.route")
                .OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => Convert.ToBase64String(x.ToByteArray())));
            (Guid Value, string withoutRoute) routeKey = (point.InstanceId.Value, withoutRoute);
            if (routeProfiles.TryGetValue(routeKey, out bool previousRoute) && previousRoute != hasRoute)
                return Empty("AmbiguousSource");
            routeProfiles[routeKey] = hasRoute;
            bool cumulative = metric.Histogram.AggregationTemporality == AggregationTemporality.Cumulative;
            if (!cumulative && metric.Histogram.AggregationTemporality != AggregationTemporality.Delta) return Empty("Incomplete");
            ulong start = histogram.StartTimeUnixNano;
            ulong end = histogram.TimeUnixNano;
            if (!cumulative && (start < fromNano || end > toNano)) return Empty("Incomplete");
            if (!groups.TryGetValue(identity.Encoded, out Series? series))
                groups.Add(identity.Encoded, series = new Series(cumulative, ServiceHttpMetricsReader.IsError(histogram.Attributes)));
            if (series.Cumulative != cumulative) return Empty("Incomplete");
            series.Samples.Add(new(start, end, histogram.Count, histogram.Sum));
            return null;
        }
        IOrderedQueryable<MetricPoint> raw = db.MetricPoints.AsNoTracking().Include(x => x.Context)
            .Where(x => x.ServiceId == serviceId && x.Kind == 3 && (x.Context.MetricNameBytes == name || x.Context.MetricNameBytes == null) && x.OccurredAt >= from && x.OccurredAt <= to)
            .OrderBy(x => x.OccurredAt);
        var right = db.MetricPoints.AsNoTracking()
            .Where(x => x.ServiceId == serviceId && x.Kind == 3 && (x.Context.MetricNameBytes == name || x.Context.MetricNameBytes == null) && x.OccurredAt > to)
            .Where(x => !db.MetricRollupWindows.Any(window => window.ServiceId == serviceId && window.WindowStart >= to && window.IsComplete &&
                window.ProjectedRevision == window.InputRevision && window.ProjectionVersion == MetricRollupMaterializer.ProjectionVersion &&
                x.OccurredAt > window.WindowStart && x.OccurredAt < window.WindowStart.AddMinutes(5)))
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.RowId)
            .Select(x => new { x.PointPayload, x.Context.MetricPayload });
        try
        {
            ulong toNano = checked((ulong)(to - DateTimeOffset.UnixEpoch).Ticks * 100);
            await foreach (var candidate in right.AsAsyncEnumerable().WithCancellation(token))
            {
                Metric metric = Metric.Parser.ParseFrom(candidate.MetricPayload);
                if (metric.Name != "http.server.request.duration" || metric.Histogram?.AggregationTemporality != AggregationTemporality.Delta) continue;
                HistogramDataPoint point = HistogramDataPoint.Parser.ParseFrom(candidate.PointPayload);
                if (point.StartTimeUnixNano < toNano && point.TimeUnixNano > toNano) return Empty("Incomplete");
            }
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or OverflowException)
        { return Empty("Incomplete"); }
        try
        {
            await foreach (MetricPoint? point in raw.AsAsyncEnumerable().WithCancellation(token))
            {
                ServiceHttpMetrics? error = Accumulate(point);
                if (error is not null) return error;
            }
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or OverflowException or ArgumentOutOfRangeException)
        { return Empty("Incomplete"); }
        if (pruned.Length > 0)
        {
            long[] ids = pruned.Select(x => x.Id).ToArray();
            IQueryable<MetricRollupSeries> projections = db.MetricRollupSeries.AsNoTracking().Where(x => ids.Contains(x.WindowRowId));
            try
            {
                await foreach (MetricRollupSeries? projection in projections.AsAsyncEnumerable().WithCancellation(token))
                {
                    const long permitted = (long)(MetricRollupQuality.StatisticsUnverified | MetricRollupQuality.ExemplarsRequireRaw);
                    if (projection.ResultPayload is null) return Empty("Incomplete");
                    ResourceMetrics resource = ResourceMetrics.Parser.ParseFrom(MetricRollupStorage.Decode(projection.ResultVersion,
                        projection.ResultPayload, projection.UncompressedPayloadBytes));
                    foreach (ScopeMetrics? scope in resource.ScopeMetrics)
                    foreach (Metric? metric in scope.Metrics)
                    {
                        if (metric.Name != "http.server.request.duration") continue;
                        if (resource.Resource is null || metric.Histogram is null || (projection.QualityFlags & ~permitted) != 0)
                            return Empty("Incomplete");
                        Metric metadata = metric.Clone();
                        metadata.Histogram.DataPoints.Clear();
                        MetricContext context = new()
                        { ServiceId = serviceId, ResourcePayload = resource.Resource.ToByteArray(),
                            ScopePayload = scope.Scope?.ToByteArray() ?? [], MetricPayload = metadata.ToByteArray(),
                            ResourceSchemaUrl = resource.SchemaUrl, ScopeSchemaUrl = scope.SchemaUrl };
                        foreach (HistogramDataPoint? sample in metric.Histogram.DataPoints)
                        {
                            DateTimeOffset at = DateTimeOffset.UnixEpoch.AddTicks(checked((long)(sample.TimeUnixNano / 100)));
                            DateTimeOffset starts = DateTimeOffset.UnixEpoch.AddTicks(checked((long)(sample.StartTimeUnixNano / 100)));
                            if (metric.Histogram.AggregationTemporality == AggregationTemporality.Delta &&
                                starts < to && at > from && (starts < from || at > to)) return Empty("Incomplete");
                            if (at < from || at > to) continue;
                            ServiceHttpMetrics? error = Accumulate(new MetricPoint { ServiceId = serviceId, InstanceId = projection.InstanceId, Context = context,
                                Kind = 3, OccurredAt = at, ReceivedAt = at, PointPayload = sample.ToByteArray() });
                            if (error is not null) return error;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidDataException or OverflowException or ArgumentOutOfRangeException)
            { return Empty("Incomplete"); }
        }
        WindowVersion[]? after = await WindowVersionsAsync(db, serviceId, from, fenceEnd, token);
        DateTimeOffset? retainedAfter = await db.Services.AsNoTracking().Where(x => x.Id == serviceId)
            .Select(x => x.MetricRetainedAfter).SingleAsync(token);
        if (retainedAfter != source.MetricRetainedAfter || before.Length != after.Length ||
            before.Where((window, index) => window.Id != after[index].Id ||
                !window.Version.AsSpan().SequenceEqual(after[index].Version)).Any()) return Empty("Changed");
        try
        {
            if (groups.Count == 0) return Empty("NoData");
            long count = 0;
            double duration = 0, errors = 0;
            bool errorsKnown = true;
            ulong? earliest = null, latest = null;
            foreach (Series? series in groups.Values)
            {
                if (!HttpHistogramRange.TryCalculate(series.Samples, series.Cumulative, out HttpHistogramRange.Total total)) return Empty("Incomplete");
                earliest = earliest is null ? total.From : Math.Max(earliest.Value, total.From);
                latest = latest is null ? total.To : Math.Min(latest.Value, total.To);
            }
            if (earliest is null || latest is null || earliest >= latest) return Empty("Incomplete");
            foreach (Series? series in groups.Values)
            {
                List<HttpHistogramRange.Sample>? samples = series.Samples.Where(sample => sample.End >= earliest && sample.End <= latest &&
                    (series.Cumulative || sample.Start >= earliest)).OrderBy(sample => sample.End).ToList();
                // A reset inside the range needs the previous epoch's final sample to
                // distinguish its first observation from the beginning of a series.
                if (series.Cumulative && samples.Count > 0 && samples[0].Start >= earliest)
                {
                    HttpHistogramRange.Sample preceding = series.Samples.Where(sample => sample.End < earliest)
                        .OrderByDescending(sample => sample.End).FirstOrDefault();
                    if (preceding.End != 0) samples.Insert(0, preceding);
                }
                if (!HttpHistogramRange.TryCalculate(samples, series.Cumulative, out HttpHistogramRange.Total total) ||
                    total.From != earliest || total.To != latest) return Empty("Incomplete");
                count = checked(count + (long)total.Count);
                duration += total.Sum;
                if (series.Error is null) errorsKnown = false;
                else if (series.Error.Value) errors += total.Count;
            }
            if (!double.IsFinite(duration) || duration > double.MaxValue / 1000) return Empty("Incomplete");
            return new("Available", DateTimeOffset.UnixEpoch.AddTicks(checked((long)(earliest!.Value / 100))),
                DateTimeOffset.UnixEpoch.AddTicks(checked((long)(latest!.Value / 100))), count,
                count > 0 ? duration * 1000 / count : null, count > 0 && errorsKnown ? errors / count : null);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or OverflowException or ArgumentOutOfRangeException)
        { return Empty("Incomplete"); }
    }

    private static ServiceHttpMetrics Empty(string state) => new(state, null, null, null, null, null);
    private static Task<WindowVersion[]> WindowVersionsAsync(ServiceObservabilityDbContext db, Guid serviceId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken token) => db.MetricRollupWindows.AsNoTracking()
        .Where(x => x.ServiceId == serviceId && x.WindowStart <= to && x.WindowStart.AddMinutes(5) >= from)
        .OrderBy(x => x.WindowStart)
        .Select(x => new WindowVersion(x.RowId, x.WindowStart, x.Version, x.RawPruned, x.IsComplete, x.InputRevision, x.ProjectedRevision, x.ProjectionVersion)).ToArrayAsync(token);

    private sealed record WindowVersion(long Id, DateTimeOffset Start, byte[] Version, bool RawPruned, bool IsComplete,
        long InputRevision, long? ProjectedRevision, int? ProjectionVersion);
    private sealed record Series(bool Cumulative, bool? Error)
    {
        public List<HttpHistogramRange.Sample> Samples { get; } = [];
    }

    private sealed record SeriesOwner(Guid MetricSeriesScope, DateTimeOffset? MetricRetainedAfter);
}
