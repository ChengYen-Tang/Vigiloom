using Vigiloom.Contracts.Publishing;
using Vigiloom.Web.Client.Services;
using Vigiloom.Web.Publishing;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class BrowserTimeTests
{
    [TestMethod]
    public void TaipeiCrossesYearBoundaryAndInputsRoundTripToUtc()
    {
        BrowserTime taipei = BrowserTime.FromId("Asia/Taipei");
        DateTimeOffset instant = new(2026, 12, 31, 18, 9, 57, TimeSpan.Zero);
        Assert.AreEqual("2027-01-01 02:09:57", taipei.Format(instant, "yyyy-MM-dd HH:mm:ss"));
        Assert.AreEqual(new DateOnly(2027, 1, 1), taipei.Day(instant));
        Assert.AreEqual("2027-01-01T02:09", taipei.Input(instant));
        Assert.IsTrue(taipei.TryRead(taipei.Input(instant, seconds: true), default, out DateTimeOffset utc));
        Assert.AreEqual(instant, utc);
        Assert.AreEqual(TimeSpan.Zero, utc.Offset);
        Assert.AreEqual("UTC", BrowserTime.FromId("../invalid").Label);
        Assert.AreEqual("UTC", BrowserTime.FromId(null).Label);
    }

    [TestMethod]
    public void CalendarWindowsFollowDstAndPagingPreservesRepeatedHour()
    {
        BrowserTime eastern = BrowserTime.FromId("America/New_York");
        Assert.IsFalse(eastern.TryRead("2026-03-08T02:30", default, out _));
        Assert.IsTrue(eastern.TryRead("2026-11-01T01:30", default, out DateTimeOffset first));
        Assert.IsTrue(eastern.TryRead("2026-11-01T01:30", default, out DateTimeOffset second, end: true));
        Assert.AreEqual(TimeSpan.FromHours(1), second - first);
        Assert.IsTrue(eastern.TryRead(BrowserTime.Link(second), default, out DateTimeOffset nextPage));
        Assert.AreEqual(second, nextPage);
        Assert.AreEqual(TimeSpan.FromHours(23), eastern.StartOfDay(new(2026, 3, 9)) - eastern.StartOfDay(new(2026, 3, 8)));
        DateTimeOffset start = eastern.StartOfDay(new(2026, 11, 1));
        IReadOnlyList<PublicHealthDay> days = PublicServiceHistoryReader.ToDays(start, start.AddHours(26), [], eastern);
        Assert.HasCount(2, days);
        Assert.AreEqual(start.AddHours(25), days[0].To);
        Assert.AreEqual(days[0].To, days[1].From);
    }
}
