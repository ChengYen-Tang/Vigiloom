using Vigiloom.Contracts.Agent;
using Vigiloom.Security.Application.Detection;

namespace Vigiloom.Security.Tests.Detection;

[TestClass]
public sealed class SigmaFieldConditionTests
{
    [TestMethod]
    public void Evaluate_ValuesRespectOrAndAll()
    {
        HostEvent log = Event(new() { ["CommandLine"] = ["cmd.exe /c whoami"] });
        SigmaPattern[] alternatives = [new("powershell", "contains"), new("WHOAMI", "contains")];
        Assert.AreEqual(SigmaMatch.Yes, new SigmaFieldCondition("CommandLine", alternatives).Evaluate(log));
        Assert.AreEqual(SigmaMatch.No, new SigmaFieldCondition("CommandLine", alternatives, all: true).Evaluate(log));
    }

    [TestMethod]
    public void Evaluate_MissingAndOpaqueFieldsDoNotBecomeFalseEvidence()
    {
        HostEvent noFields = Event([]);
        SigmaFieldCondition equals = new("TargetUserName", [new("alice")]);
        Assert.AreEqual(SigmaMatch.Unknown, equals.Evaluate(noFields));
        SigmaFieldCondition absent = new("TargetUserName", [], exists: false);
        Assert.AreEqual(SigmaMatch.Yes, absent.Evaluate(noFields));
        Assert.AreEqual(SigmaMatch.Unknown, absent.Evaluate(noFields with { HasOpaqueFields = true }));
        Assert.AreEqual(SigmaMatch.Unknown, absent.Evaluate(noFields with { Status = HostEventStatus.Gap }));
    }

    private static HostEvent Event(Dictionary<string, List<string>> fields) => new(HostEventStatus.Ready, AgentLogSourceKind.TextFile, fields);
}
