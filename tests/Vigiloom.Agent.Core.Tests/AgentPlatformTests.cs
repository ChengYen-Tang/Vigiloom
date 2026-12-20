using System.Text.Json;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class AgentPlatformTests
{
    [TestMethod]
    public void LegacyHeartbeatPreservesProcessAndCollectionStatus()
    {
        AgentRuntimeReport original = new("1.2.3", "linux-x64-compat", 20, 4096,
            Capabilities: new(AgentFeatures.All, AgentFeatures.Metrics), CpuFeatures: AgentCpuFeatures.Sse3);
        AgentRuntimeReport fallback = AgentHeartbeatClient.LegacyRuntime(original);
        Assert.AreEqual(original with { RuntimeIdentifier = "linux-x64", CpuFeatures = null }, fallback);
        Assert.DoesNotContain("CpuFeatures", JsonSerializer.Serialize(fallback));
    }

    [TestMethod]
    public void RequiresEveryStandardInstructionAndMatchingPlatform()
    {
        foreach (AgentCpuFeatures feature in Enum.GetValues<AgentCpuFeatures>())
        {
            if (feature is AgentCpuFeatures.None or AgentCpuFeatures.Standard) continue;
            AgentCpuFeatures limited = AgentCpuFeatures.Standard & ~feature;
            Assert.IsFalse(AgentPlatform.CanAssign("linux-x64-compat", limited, "linux-x64"));
            Assert.IsTrue(AgentPlatform.CanAssign("linux-x64-compat", limited, "linux-x64-compat"));
        }
        Assert.IsTrue(AgentPlatform.CanAssign("win-x64-compat", AgentCpuFeatures.Standard, "win-x64"));
        Assert.IsTrue(AgentPlatform.CanRun("win-x64", AgentCpuFeatures.Standard, "win-x64-compat"));
        Assert.IsFalse(AgentPlatform.CanRun("win-x64", AgentCpuFeatures.Standard, "linux-x64-compat"));
        Assert.IsFalse(AgentPlatform.IsValid("linux-x64-compat-compat"));
        Assert.IsFalse(AgentPlatform.CanAssign("win-x64", null, "win-x64-compat"));
        Assert.IsTrue(AgentPlatform.CanAssign("win-x64", null, "win-x64"));
    }
}
