using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Tests;

[TestClass]
public sealed class WindowsEventBatchTests
{
    [TestMethod]
    public void Expand_PreservesEmptySlotsAndChecksFinalSize()
    {
        const char slot = WindowsEventLayout.Separator;
        Assert.AreEqual("a🚀b", WindowsEventLayout.Expand($"a{slot}{slot}b{slot}", $"{slot}🚀{slot}"));
        Assert.AreEqual("", WindowsEventLayout.Expand(slot.ToString(), ""));
        string maximum = new('x', AgentLogBatchCodec.MaximumContentCharacters);
        Assert.AreEqual(maximum, WindowsEventLayout.Expand(slot.ToString(), maximum));
        Assert.Throws<InvalidDataException>(() => WindowsEventLayout.Expand($"a{slot}", maximum));
        Assert.Throws<InvalidDataException>(() => WindowsEventLayout.Expand(slot.ToString(), $"a{slot}b"));
        Assert.Throws<InvalidDataException>(() => WindowsEventLayout.Expand("no fields", ""));
    }

    [TestMethod]
    public void SharedLayoutsPreserveOriginalBytesForReplayIncludingUnmappedRecords()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System><Provider Name='Example'/><Channel>System</Channel></System>
            <EventData><Data Name="Image">C:\應用🚀.exe</Data><Data Name="Image">a &amp; b</Data><Data> 'x' > y </Data><Data Name="Empty"></Data></EventData></Event>
            """;
        Assert.IsTrue(WindowsEventLayout.TrySplit(xml, out WindowsEventLayout first));
        Assert.IsTrue(WindowsEventLayout.TrySplit(xml.Replace("應用🚀", "another", StringComparison.Ordinal), out WindowsEventLayout other));
        Assert.AreEqual(first.Pattern, other.Pattern);
        Assert.IsFalse(first.Pattern.Contains("應用", StringComparison.Ordinal));
        Assert.AreEqual(xml, WindowsEventLayout.Expand(first.Pattern, first.Values));
        Assert.IsFalse(WindowsEventLayout.TrySplit("<Event xmlns='x'><![CDATA[abc]]></Event>", out _));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentLogRecord item = new(Guid.CreateVersion7(), now, xml, "Example", 1, null, null, null);
        AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, Guid.CreateVersion7(),
            AgentLogSourceKind.WindowsEvent, "System", 1,
            [item, item with { MessageId = Guid.CreateVersion7() }, item with { MessageId = Guid.CreateVersion7(), Content = "unstructured" },
             new(Guid.CreateVersion7(), now, "", null, null, null, null, null, new(AgentLogGapReason.CursorLost, null))]);
        byte[] raw = AgentLogBatchCodec.Serialize(batch);
        byte[]? compact = WindowsEventBatch.Pack(batch, raw);
        Assert.IsNotNull(compact);
        Assert.IsLessThan(raw.Length, compact.Length);
        Assert.AreSequenceEqual(raw, WindowsEventBatch.Unpack(compact)!);
        Assert.IsNull(WindowsEventBatch.Pack(batch, Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(raw))));
        JsonNode envelope = JsonNode.Parse(compact)!;
        envelope["slots"]![0] = 999;
        Assert.IsNull(WindowsEventBatch.Unpack(JsonSerializer.SerializeToUtf8Bytes(envelope)));
        envelope["slots"]![0] = 1;
        envelope["batch"]!["items"]![0] = null;
        Assert.IsNull(WindowsEventBatch.Unpack(JsonSerializer.SerializeToUtf8Bytes(envelope)));
        Assert.Throws<InvalidDataException>(() => WindowsEventLayout.Expand(first.Pattern, ""));
    }
}
