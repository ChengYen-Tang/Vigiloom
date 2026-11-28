using Vigiloom.Contracts.Agent;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
public sealed class AgentOverridesValidationTests
{
    [TestMethod]
    public void InheritedValuesAreValidAndOutOfRangeOverridesAreRejected()
    {
        Assert.IsTrue(AgentOverridesValidation.Valid(new AgentSettingsOverrides(null, null, null)));
        Assert.IsFalse(AgentOverridesValidation.Valid(new AgentSettingsOverrides(-1, null, null)));
        Assert.IsTrue(AgentOverridesValidation.Valid(new AgentQueueCapacityOverrides(null, null)));
        Assert.IsFalse(AgentOverridesValidation.Valid(new AgentQueueCapacityOverrides(-1, null)));
        Assert.IsTrue(AgentOverridesValidation.Valid(new AgentMetricSettingsOverrides(null, null)));
        Assert.IsFalse(AgentOverridesValidation.Valid(new AgentMetricSettingsOverrides(-1, null)));
    }
}
