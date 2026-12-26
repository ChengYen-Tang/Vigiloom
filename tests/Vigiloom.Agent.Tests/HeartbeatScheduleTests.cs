using Microsoft.Extensions.Time.Testing;
using Vigiloom.Agent.Hosting;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class HeartbeatScheduleTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(30, 0)]
    [DataRow(30, 1731)]
    [DataRow(10, 3000)]
    public async Task OnlyFirstTickIsAdvanced(int seconds, int advanceMs)
    {
        FakeTimeProvider clock = new();
        using HeartbeatSchedule schedule = new(clock, advanceMs);
        schedule.SetInterval(seconds);
        await ExpectTickAfterAsync(seconds * 1000 - advanceMs);
        await ExpectTickAfterAsync(seconds * 1000);
        seconds = 60;
        schedule.SetInterval(seconds);
        await ExpectTickAfterAsync(60000);

        async Task ExpectTickAfterAsync(int milliseconds)
        {
            Task<bool> tick = schedule.WaitForNextTickAsync(TestContext.CancellationToken).AsTask();
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds - 1));
            schedule.SetInterval(seconds);
            Assert.IsFalse(tick.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.IsTrue(await tick.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken));
        }
    }
}
