using Vigiloom.Observability.Application.Health;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Observability.Tests.Health;

[TestClass]
public sealed class HealthTimelineTests
{
    [TestMethod]
    public void ChangesRequireAnAggregateTransitionAndOnlyRecoverAfterAnOutage()
    {
        Guid service = Guid.CreateVersion7(), a = Guid.CreateVersion7(), b = Guid.CreateVersion7();
        DateTimeOffset start = DateTimeOffset.UtcNow, end = start.AddHours(1);
        HealthTimelineResult timeline = HealthTimeline.Aggregate(start, end,
        [
            new(a, EvaluatedHealth.Healthy, start.AddMinutes(1), start.AddMinutes(5)),
            new(a, EvaluatedHealth.Unhealthy, start.AddMinutes(5), start.AddMinutes(20)),
            new(a, EvaluatedHealth.Healthy, start.AddMinutes(20), end),
            new(b, EvaluatedHealth.Healthy, start.AddMinutes(1), start.AddMinutes(10)),
            new(b, EvaluatedHealth.Unhealthy, start.AddMinutes(10), start.AddMinutes(25)),
            new(b, EvaluatedHealth.Healthy, start.AddMinutes(25), end)
        ]);
        MonitoringChange[] changes = HealthHistoryReader.Changes(service, timeline.Segments).ToArray();
        Assert.HasCount(4, changes);
        Assert.AreEqual(MonitoringChangeKind.ServiceDegraded, changes[0].Kind);
        Assert.AreEqual(MonitoringChangeKind.ServiceUnhealthy, changes[1].Kind);
        Assert.AreEqual(new MonitoringChange(service, start.AddMinutes(20), MonitoringChangeKind.ServiceDegraded), changes[2]);
        Assert.AreEqual(new MonitoringChange(service, start.AddMinutes(25), MonitoringChangeKind.ServiceRecovered), changes[3]);
        Assert.IsEmpty(HealthHistoryReader.Changes(service, HealthTimeline.Aggregate(start, end,
            [new(a, EvaluatedHealth.Unhealthy, start.AddHours(-1), end)]).Segments));
    }

    [TestMethod]
    public void Aggregate_UsesDurationsAndUnknownCoverageInsteadOfCountingChecks()
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Guid target = Guid.CreateVersion7();
        HealthTimelineResult? result = HealthTimeline.Aggregate(start, start.AddMinutes(60),
        [
            new(target, EvaluatedHealth.Healthy, start, start.AddMinutes(45)),
            new(target, EvaluatedHealth.Degraded, start.AddMinutes(45), start.AddMinutes(50)),
            new(target, EvaluatedHealth.Unhealthy, start.AddMinutes(50), start.AddMinutes(55))
        ]);
        Assert.AreEqual(TimeSpan.FromMinutes(45), result.Healthy);
        Assert.AreEqual(TimeSpan.FromMinutes(5), result.Unknown);
        Assert.AreEqual(45d / 55d, result.Availability!.Value, 0.000001);
        Assert.AreEqual(55d / 60d, result.Coverage, 0.000001);
    }

    [TestMethod]
    public void Aggregate_CombinesConcurrentInstancesAndPreservesUnknown()
    {
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Guid a = Guid.CreateVersion7(); Guid b = Guid.CreateVersion7();
        HealthTimelineResult? result = HealthTimeline.Aggregate(start, start.AddMinutes(30),
        [
            new(a, EvaluatedHealth.Healthy, start, start.AddMinutes(30)),
            new(b, EvaluatedHealth.Unknown, start, start.AddMinutes(10)),
            new(b, EvaluatedHealth.Unhealthy, start.AddMinutes(10), start.AddMinutes(20)),
            new(b, EvaluatedHealth.Healthy, start.AddMinutes(20), start.AddMinutes(30))
        ]);
        Assert.HasCount(3, result.Segments);
        Assert.AreEqual(EvaluatedHealth.Unknown, result.Segments[0].State);
        Assert.AreEqual(EvaluatedHealth.Degraded, result.Segments[1].State);
        Assert.AreEqual(EvaluatedHealth.Healthy, result.Segments[2].State);
        Assert.AreEqual(0.5, result.Availability!.Value, 0.000001);
        Assert.AreEqual(2d / 3d, result.Coverage, 0.000001);
    }

    [TestMethod]
    public void Aggregate_NoParticipants_ReturnsUnknownWithoutAvailability()
    {
        DateTimeOffset start = DateTimeOffset.UnixEpoch;
        HealthTimelineResult result = HealthTimeline.Aggregate(start, start.AddHours(1), []);
        Assert.AreEqual(TimeSpan.FromHours(1), result.Unknown);
        Assert.IsNull(result.Availability);
        Assert.AreEqual(0d, result.Coverage);
    }
}
