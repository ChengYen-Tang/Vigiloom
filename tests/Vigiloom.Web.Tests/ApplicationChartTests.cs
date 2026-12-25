using Vigiloom.Contracts.Services;
using Vigiloom.Web.Client.Components;
using Vigiloom.Web.Components.Applications;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class ApplicationChartTests
{
    [TestMethod]
    public void EmptyInputHasNoPoints() => Assert.IsEmpty(ApplicationWorkspace.ChartPoints([]));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PreservesSamplesAndBreaksAcrossMissingDaysAndMinutes(bool shuffled)
    {
        DateTimeOffset start = DateTimeOffset.UnixEpoch;
        DateTimeOffset day = start.AddDays(2);
        ServiceStabilityBucket first = new(start, true, 2, 0, 3, false, false) { P95Milliseconds = 5 };
        ServiceStabilityBucket second = new(day, false, 1, 0, 2, false, false) { P95Milliseconds = 2 };
        ServiceStabilityBucket third = second with { Start = day.AddMinutes(1), P95Milliseconds = null };
        ServiceStabilityBucket fourth = second with { Start = day.AddMinutes(6), P95Milliseconds = 0 };
        ServiceStabilityBucket[] samples = shuffled ? [third, second, fourth, first] : [first, second, third, fourth];

        IReadOnlyList<TimeSeriesPoint> actual = ApplicationWorkspace.ChartPoints(samples);

        TimeSeriesPoint[] expected = [new(start, 5), new(start.AddDays(1), null), new(day, 2),
            new(day.AddMinutes(1), null), new(day.AddMinutes(2), null), new(day.AddMinutes(6), 0)];
        Assert.AreSequenceEqual(expected, actual);
        Assert.AreSame(shuffled ? third : first, samples[0]);
    }
}
