namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Combines ordered histogram observations from one series across a selected range.</summary>
internal static class HttpHistogramRange
{
    internal readonly record struct Sample(ulong Start, ulong End, ulong Count, double Sum);
    internal readonly record struct Total(ulong Count, double Sum, ulong From, ulong To);

    internal static bool TryCalculate(IReadOnlyList<Sample> samples, bool cumulative, out Total total)
    {
        total = default;
        if (samples.Count == 0) return false;
        Sample[] ordered = samples.OrderBy(x => x.End).ThenBy(x => x.Start).ToArray();
        ulong count = 0;
        double sum = 0;
        ulong? from = null;
        ulong to = 0;
        Sample? previous = null;
        try
        {
            foreach (Sample current in ordered)
            {
                if (current.Start == 0 || current.Start >= current.End || !double.IsFinite(current.Sum) || current.Sum < 0)
                    return false;
                if (current.Count == 0 && current.Sum != 0) return false;
                if (cumulative)
                {
                    if (previous is { } prior && current.Start == prior.Start)
                    {
                        if (current.End <= prior.End || current.Count < prior.Count || current.Sum < prior.Sum)
                            return false;
                        if (current.Count == prior.Count && current.Sum != prior.Sum) return false;
                        count = checked(count + current.Count - prior.Count);
                        sum += current.Sum - prior.Sum;
                        from ??= prior.End;
                        to = current.End;
                    }
                    else if (previous is { } preceding && current.Start < preceding.End)
                        return false;
                    else if (previous is not null)
                    {
                        count = checked(count + current.Count);
                        sum += current.Sum;
                        from ??= current.Start;
                        to = current.End;
                    }
                }
                else
                {
                    if (previous is { } prior && current.Start < prior.End) return false;
                    count = checked(count + current.Count);
                    sum += current.Sum;
                    from ??= current.Start;
                    to = current.End;
                }
                if (!double.IsFinite(sum)) return false;
                previous = current;
            }
        }
        catch (OverflowException) { return false; }
        if (from is null || to <= from) return false;
        total = new(count, sum, from.Value, to);
        return true;
    }
}
