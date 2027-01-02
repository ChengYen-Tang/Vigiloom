using Vigiloom.HostMonitoring.Domain;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
public sealed class HeartbeatChangeTests
{
    [TestMethod]
    public void OnlyGapsAtOrBeyondTheConfiguredTimeoutProduceTransitions()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        HostAgentStatus status = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1, start.AddMinutes(-5));
        status.RecordHeartbeat(start);
        status.RecordHeartbeat(start.AddSeconds(89));
        status.RecordHeartbeat(start);
        Assert.AreEqual(start, status.FirstHeartbeatAt);
        Assert.AreEqual(start.AddSeconds(89), status.LastHeartbeatAt);
        Assert.IsNull(status.LastInterruptedAt);
        Assert.IsNull(status.LastRecoveredAt);
        status.RecordHeartbeat(start.AddSeconds(179));
        Assert.AreEqual(start.AddSeconds(179), status.LastInterruptedAt);
        Assert.AreEqual(start.AddSeconds(179), status.LastRecoveredAt);
        status.WidenHeartbeatSafety(60);
        status.RecordHeartbeat(start.AddSeconds(300));
        Assert.AreEqual(start.AddSeconds(179), status.LastRecoveredAt);
        status.RecordHeartbeat(start.AddSeconds(500));
        status.RecordHeartbeat(start.AddSeconds(500));
        Assert.AreEqual(start.AddSeconds(480), status.LastInterruptedAt);
        Assert.AreEqual(start.AddSeconds(500), status.LastRecoveredAt);
        Assert.AreEqual(start.AddSeconds(179), status.PreviousRecoveredAt);
        Assert.AreEqual(start, status.FirstHeartbeatAt);
    }
}
