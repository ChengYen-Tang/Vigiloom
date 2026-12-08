using System.Text;
using Vigiloom.Contracts.Agent;
using Vigiloom.Security.Application.Detection;

namespace Vigiloom.Security.Tests.Detection;

[TestClass]
public sealed class IocMatcherTests
{
    [TestMethod]
    public void Match_UsesStructuredFieldsAndKeepsSourceLines()
    {
        IocMatcher matcher = new(Encoding.UTF8.GetBytes("# hash\nD41D8CD98F00B204E9800998ECF8427E;test\n"),
            Encoding.UTF8.GetBytes("# address\n192.0.2.1\nExample.org\n"));
        HostEvent hostEvent = new(HostEventStatus.Ready, AgentLogSourceKind.WindowsEvent,
            new Dictionary<string, List<string>>
            {
                ["DestinationIp"] = ["192.0.2.1"],
                ["QueryName"] = ["EXAMPLE.ORG", "sub.example.org"],
                ["Hashes"] = ["SHA256=invalid,MD5=D41D8CD98F00B204E9800998ECF8427E"],
                ["CommandLine"] = ["example.org"]
            });

        IocMatch[] matches = matcher.Match(hostEvent).ToArray();
        Assert.AreSequenceEqual(new[] { "ip:2", "domain:3", "md5:2" },
            matches.Select(x => $"{x.Kind}:{x.SourceLine}").ToArray(), SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public void Match_DoesNotTreatMissingOrInvalidEventsAsCleanMatches()
    {
        IocMatcher matcher = new([], "192.0.2.1"u8.ToArray());
        Dictionary<string, List<string>> fields = new() { ["DestinationIp"] = ["192.0.2.1"] };
        Assert.IsEmpty(matcher.Match(new(HostEventStatus.Gap, AgentLogSourceKind.WindowsEvent, fields)));
        Assert.IsEmpty(matcher.Match(new(HostEventStatus.Invalid, AgentLogSourceKind.WindowsEvent, fields)));
    }
}
