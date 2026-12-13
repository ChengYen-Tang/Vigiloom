using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Hosting;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class ModuleStatusTests
{
    [TestMethod]
    public void AnotherSourceCannotClearAFailure()
    {
        SourceFailures<int> failed = new();
        failed.Add(1);
        Assert.IsFalse(failed.Recovered(2));
        Assert.IsTrue(failed.Recovered(1));
        failed.Add(2);
        Assert.IsTrue(failed.RetiredLastFailure([1]));
        Assert.IsTrue(failed.Recovered(1));
    }

    [TestMethod]
    public void RetiringLastFailedScopeClearsWarningWithoutReportingACollection()
    {
        AgentSettingsOwner owner = new(Guid.CreateVersion7(), "https://localhost/", "agent");
        AgentModuleFailures tracker = new(TimeProvider.System);
        SourceFailures<int> failed = new();
        failed.Add(1);
        failed.Add(2);
        tracker.Record(owner, AgentModule.Integrity);
        Assert.IsFalse(failed.RetiredLastFailure([2]));
        Assert.IsTrue(failed.RetiredLastFailure([]));
        tracker.Reset(owner, AgentModule.Integrity);
        Assert.IsEmpty(tracker.Snapshot(owner).Failures);
        Assert.AreEqual(AgentFeatures.None, tracker.Snapshot(owner).Ready);
    }

    [TestMethod]
    public void RecoveryIsScopedToModuleAndRegistration()
    {
        AgentModuleFailures tracker = new(TimeProvider.System);
        AgentSettingsOwner owner = new(Guid.CreateVersion7(), "https://localhost/", "agent");
        AgentSettingsOwner other = owner with { AgentId = Guid.CreateVersion7() };
        tracker.Record(owner, AgentModule.Metrics);
        tracker.Record(owner, AgentModule.Logs);
        tracker.ReportSuccess(other, AgentModule.Metrics);
        Assert.HasCount(2, tracker.Snapshot(owner).Failures);
        tracker.ReportSuccess(owner, AgentModule.Metrics);
        Assert.AreEqual(AgentModule.Logs, tracker.Snapshot(owner).Failures.Single().Module);
        Assert.AreEqual(AgentFeatures.Metrics, tracker.Snapshot(owner).Ready);
        Assert.AreEqual(AgentFeatures.None, tracker.Snapshot(other).Ready);
        tracker.Record(owner, AgentModule.Metrics);
        Assert.AreEqual(AgentFeatures.None, tracker.Snapshot(owner).Ready);
    }
}
