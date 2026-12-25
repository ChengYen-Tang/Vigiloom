using Vigiloom.Contracts.Agent;
using Vigiloom.Operations.Domain.Logs;

namespace Vigiloom.Operations.Tests;

[TestClass]
public sealed class LogDescriptionTests
{
    [TestMethod]
    [DataRow("iNfo", "Information")]
    [DataRow("wArn", "Warning")]
    [DataRow("Notice", "Notice")]
    [DataRow(null, null)]
    public void TextLogLevelsKeepUnknownValuesAndExpandAliases(string? level, string? expected) =>
        Assert.AreEqual(expected, HostLogLevels.Display(AgentLogSourceKind.TextFile, level));

    [TestMethod]
    public void InvalidNativePayloadKeepsEvidenceAndFitsSummaryColumn()
    {
        AgentLogRecord item = new(Guid.CreateVersion7(), null, "<Event>", new string('a', 256), 1, "4", null, null);
        AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), DateTimeOffset.UtcNow,
            Guid.CreateVersion7(), AgentLogSourceKind.WindowsEvent, "System", 1, [item]);
        HostLog log = new(Guid.CreateVersion7(), batch, 0, DateTimeOffset.UtcNow);
        Assert.AreEqual(240, log.Summary!.Length);
        Assert.IsTrue(log.Matches(batch, item));
    }

    [TestMethod]
    public void NativeFiltersAndBadgesAgree()
    {
        foreach (AgentLogSourceKind kind in new[] { AgentLogSourceKind.WindowsEvent, AgentLogSourceKind.Journal })
        {
            for (int value = 0; value <= 7; value++)
            {
                string code = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string label = HostLogLevels.Display(kind, code)!;
                Assert.Contains(code, HostLogLevels.Codes(kind, label));
            }
        }
        Assert.AreEqual("Information", HostLogLevels.Display(AgentLogSourceKind.WindowsEvent, "4"));
        Assert.AreEqual("Warning", HostLogLevels.Display(AgentLogSourceKind.Journal, "4"));
    }
}
