using Vigiloom.Security.Application.Detection.Correlation;

namespace Vigiloom.Security.Tests.Detection;

[TestClass]
public sealed class EventCountTests(TestContext context)
{
    [TestMethod]
    public void Evaluate_UsesEventTimeGroupsAndDeduplicatesRetries()
    {
        DateTimeOffset start = DateTimeOffset.Parse("2026-01-01T00:00:00+00:00");
        Guid agent = Guid.CreateVersion7();
        CountEvent first = new(agent, Guid.CreateVersion7(), start, start.AddMinutes(2), ["alice", "domain"]);
        CountEvent second = new(agent, Guid.CreateVersion7(), start.AddMinutes(1), start.AddMinutes(1), ["alice", "domain"]);
        CountEvent third = new(agent, Guid.CreateVersion7(), start.AddMinutes(2), start.AddMinutes(2), ["alice", "domain"]);
        CountEvent other = new(agent, Guid.CreateVersion7(), start.AddMinutes(2), start.AddMinutes(2), ["bob", "domain"]);
        CountResult result = EventCount.Evaluate([third, first, second, second, other], TimeSpan.FromMinutes(2), 3,
            TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), 20, context.CancellationToken);

        CountMatch match = Assert.ContainsSingle(result.Matches);
        Assert.AreEqual(third.MessageId, match.MessageId);
        Assert.AreEqual(3, match.Count);
        Assert.AreEqual(start, match.FirstEventAt);
        Assert.IsEmpty(result.Unassessed);
        Assert.IsFalse(result.CapacityExceeded);
    }

    [TestMethod]
    public void Evaluate_MissingTimeLateOrFutureEvents_AreUnassessed()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-01-01T00:00:00+00:00");
        Guid agent = Guid.CreateVersion7();
        CountEvent missing = new(agent, Guid.CreateVersion7(), null, now, ["alice"]);
        CountEvent late = new(agent, Guid.CreateVersion7(), now.AddMinutes(-6), now, ["alice"]);
        CountEvent future = new(agent, Guid.CreateVersion7(), now.AddMinutes(1), now, ["alice"]);
        CountEvent noGroup = new(agent, Guid.CreateVersion7(), now, now, []);
        CountResult result = EventCount.Evaluate([missing, late, future, noGroup], TimeSpan.FromMinutes(5), 1,
            TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), 20, context.CancellationToken);

        Assert.IsEmpty(result.Matches);
        Assert.HasCount(4, result.Unassessed);
    }

    [TestMethod]
    public void Evaluate_CapacityLimit_DoesNotReturnPartialResults()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-01-01T00:00:00+00:00");
        CountEvent[] events = Enumerable.Range(0, 3).Select(_ => new CountEvent(Guid.CreateVersion7(), Guid.CreateVersion7(), now, now, ["alice"])).ToArray();
        CountResult result = EventCount.Evaluate(events, TimeSpan.FromMinutes(1), 1, TimeSpan.Zero, TimeSpan.Zero, 2, context.CancellationToken);
        Assert.IsTrue(result.CapacityExceeded);
        Assert.IsEmpty(result.Matches);
        Assert.IsEmpty(result.Unassessed);
    }

    [TestMethod]
    public void Evaluate_GroupFields_DoNotCollideWhenValuesContainSeparators()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-01-01T00:00:00+00:00");
        Guid agent = Guid.CreateVersion7();
        CountEvent first = new(agent, Guid.CreateVersion7(), now, now, ["a|b", "c"]);
        CountEvent second = new(agent, Guid.CreateVersion7(), now, now, ["a", "b|c"]);
        CountResult result = EventCount.Evaluate([first, second], TimeSpan.FromSeconds(1), 2, TimeSpan.Zero, TimeSpan.Zero, 2, context.CancellationToken);
        Assert.IsEmpty(result.Matches);
    }

    [TestMethod]
    public void Evaluate_ObservedEmptyGroupValue_IsNotMissing()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-01-01T00:00:00+00:00");
        Guid agent = Guid.CreateVersion7();
        CountEvent first = new(agent, Guid.CreateVersion7(), now, now, [""]);
        CountEvent second = new(agent, Guid.CreateVersion7(), now, now, [""]);
        CountResult result = EventCount.Evaluate([first, second], TimeSpan.FromSeconds(1), 2, TimeSpan.Zero, TimeSpan.Zero, 2, context.CancellationToken);
        Assert.HasCount(1, result.Matches);
        Assert.IsEmpty(result.Unassessed);
    }
}
