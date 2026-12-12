using System.Buffers.Binary;
using OpenTelemetry.Proto.Metrics.V1;
using Vigiloom.Observability.Domain.Telemetry;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

/// <summary>Tracks the merged time ranges already counted for one Delta series.</summary>
internal sealed class DeltaIntervals
{
    private const int BytesPerInterval = 2 * sizeof(ulong);
    private readonly List<Interval> intervals = [];

    internal bool Changed { get; private set; }
    internal HistogramDataPoint? LatestPoint { get; set; }

    internal static DeltaIntervals Read(StabilityMetricCursor cursor, ulong cutoff)
    {
        DeltaIntervals coverage = new();
        if (cursor.DeltaIntervals is { Length: >= BytesPerInterval } bytes)
        {
            ulong lastEnd = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(bytes.Length - sizeof(ulong)));
            DateTimeOffset coveredThrough = DateTimeOffset.UnixEpoch.AddTicks((long)(lastEnd / 100));
            // An older binary can advance LastAt without updating the persisted intervals.
            if (coveredThrough >= cursor.LastAt)
            {
                for (int offset = 0; offset < bytes.Length; offset += BytesPerInterval)
                {
                    ulong end = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + sizeof(ulong)));
                    if (end >= cutoff)
                        coverage.intervals.Add(new(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset)), end));
                }
                return coverage;
            }
        }
        if (cursor.Point.Length > 0)
        {
            // Legacy cursors cannot identify which earlier points were already counted.
            ulong end = HistogramDataPoint.Parser.ParseFrom(cursor.Point).TimeUnixNano;
            if (end >= cutoff) coverage.intervals.Add(new(0, end));
        }
        return coverage;
    }

    internal (int Index, bool Overlaps, bool Covered) Find(ulong start, ulong end)
    {
        int low = 0, high = intervals.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (intervals[middle].End <= start) low = middle + 1;
            else high = middle;
        }

        if (low == intervals.Count || intervals[low].Start >= end) return (low, false, false);
        Interval overlap = intervals[low];
        return (low, true, overlap.Start <= start && overlap.End >= end);
    }

    internal void Add(int index, ulong start, ulong end)
    {
        int first = index;
        if (index > 0 && intervals[index - 1].End == start) start = intervals[--first].Start;
        if (index < intervals.Count && intervals[index].Start == end) end = intervals[index++].End;
        intervals.RemoveRange(first, index - first);
        intervals.Insert(first, new(start, end));
        Changed = true;
    }

    internal byte[] Write()
    {
        byte[] bytes = new byte[intervals.Count * BytesPerInterval];
        for (int index = 0; index < intervals.Count; index++)
        {
            int offset = index * BytesPerInterval;
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), intervals[index].Start);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset + sizeof(ulong)), intervals[index].End);
        }
        return bytes;
    }

    private readonly record struct Interval(ulong Start, ulong End);
}
