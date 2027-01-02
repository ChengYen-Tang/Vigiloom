using Vigiloom.Observability.Application.Health;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Observability.Tests.Health;

[TestClass]
public sealed class HealthAggregationTests
{
    [TestMethod]
    public void OverviewPreservesBriefOutagesAndDoesNotPaintUnknownTimeHealthy()
    {
        DateTimeOffset from = DateTimeOffset.UnixEpoch;
        ServiceStability summary = HealthHistoryReader.Summarize(Guid.CreateVersion7(),
        [
            new(EvaluatedHealth.Healthy, from.AddTicks(-1), from.AddMinutes(2), 0),
            new(EvaluatedHealth.Degraded, from.AddMinutes(2), from.AddMinutes(3), 0),
            new(EvaluatedHealth.Unhealthy, from.AddMinutes(3), from.AddMinutes(3).AddSeconds(1), 0),
            new(EvaluatedHealth.Healthy, from.AddMinutes(3).AddSeconds(1), from.AddMinutes(5), 0)
        ], from, from.AddHours(1));
        Assert.HasCount(30, summary.Cells);
        Assert.AreEqual(ServiceHealthState.Healthy, summary.Cells[0]);
        Assert.AreEqual(ServiceHealthState.Unhealthy, summary.Cells[1]);
        Assert.AreEqual(ServiceHealthState.Unknown, summary.Cells[2]);
        Assert.AreEqual(TimeSpan.FromSeconds(61), summary.Affected);
        Assert.AreEqual(TimeSpan.FromMinutes(5), summary.Observed);
        ServiceStability day = HealthHistoryReader.Summarize(Guid.CreateVersion7(),
            [new(EvaluatedHealth.Degraded, from.AddHours(-1), from.AddHours(1), 0)], from, from.AddDays(1));
        Assert.HasCount(24, day.Cells);
        Assert.AreEqual(ServiceHealthState.Degraded, day.Cells[0]);
        Assert.AreEqual(ServiceHealthState.Unknown, day.Cells[1]);
        Assert.AreEqual(TimeSpan.FromHours(1), day.Affected);
    }

    [TestMethod]
    public void Combine_EmptyOrUnknownParticipants_DoesNotClaimHealthy()
    {
        Assert.AreEqual(new HealthAggregate(EvaluatedHealth.Unknown, 0, 0), HealthAggregation.Combine([]));
        Assert.AreEqual(new HealthAggregate(EvaluatedHealth.Unknown, 2, 1),
            HealthAggregation.Combine([EvaluatedHealth.Healthy, EvaluatedHealth.Unknown]));
        Assert.AreEqual(new HealthAggregate(EvaluatedHealth.Unknown, 2, 1),
            HealthAggregation.Combine([EvaluatedHealth.Unhealthy, EvaluatedHealth.Unknown]));
    }

    [TestMethod]
    public void Combine_KnownMixedOutcomes_ReportsDegradedAndUnknownCount()
    {
        Assert.AreEqual(new HealthAggregate(EvaluatedHealth.Degraded, 3, 1),
            HealthAggregation.Combine([EvaluatedHealth.Healthy, EvaluatedHealth.Unhealthy, EvaluatedHealth.Unknown]));
        Assert.AreEqual(new HealthAggregate(EvaluatedHealth.Degraded, 2, 1),
            HealthAggregation.Combine([EvaluatedHealth.Degraded, EvaluatedHealth.Unknown]));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void Combine_UniformKnownOutcomes_PreservesState(int value)
    {
        EvaluatedHealth state = (EvaluatedHealth)value;
        Assert.AreEqual(new HealthAggregate(state, 2, 0), HealthAggregation.Combine([state, state]));
    }
}
