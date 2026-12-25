using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Tests;

[TestClass]
public sealed class AgentBatchTests
{
    [TestMethod]
    public void FullMetricBatchRejectsADuplicateAtTheEnd()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentMetricPoint[] points = Enumerable.Range(0, AgentBatchCodec.MaximumItems)
            .Select(_ => new AgentMetricPoint(Guid.CreateVersion7(), now, AgentMetricKind.CpuTotalPercent, "cpu", null, 50))
            .ToArray();
        AgentMetricBatch batch = new(AgentMetricBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, points);
        Assert.IsTrue(AgentMetricBatchCodec.TryRead(AgentMetricBatchCodec.Serialize(batch), out AgentMetricBatch? decoded));
        Assert.IsNotNull(decoded);
        Assert.AreSequenceEqual(points, decoded.Items);
        points[^1] = points[0];
        Assert.ThrowsExactly<ArgumentException>(() => AgentMetricBatchCodec.Serialize(batch));
    }

    [TestMethod]
    public void SchemaHintLeavesValidationAndLegacyPropertyOrderToTheCodec()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentBatch batch = new(AgentBatchCodec.SchemaVersion, Guid.CreateVersion7(), now, [Runtime(now)]);
        byte[] canonical = AgentBatchCodec.Serialize(batch);
        Assert.AreEqual(AgentBatchCodec.SchemaVersion, AgentBatchCodec.ReadLeadingSchemaVersion(canonical));

        using JsonDocument json = JsonDocument.Parse(canonical);
        byte[] reordered = JsonSerializer.SerializeToUtf8Bytes(json.RootElement.EnumerateObject().Reverse()
            .ToDictionary(property => property.Name, property => property.Value));
        Assert.IsNull(AgentBatchCodec.ReadLeadingSchemaVersion(reordered));
        Assert.IsTrue(AgentBatchCodec.TryRead(reordered, out _));

        string duplicate = Encoding.UTF8.GetString(canonical).Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":2", StringComparison.Ordinal);
        byte[] invalid = Encoding.UTF8.GetBytes(duplicate);
        Assert.AreEqual(AgentBatchCodec.SchemaVersion, AgentBatchCodec.ReadLeadingSchemaVersion(invalid));
        Assert.IsFalse(AgentBatchCodec.TryRead(invalid, out _));
    }

    [TestMethod]
    public void Codec_RoundTripsStableIdsAndOrderedMessages()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRuntimeMessage first = Runtime(now);
        AgentRuntimeMessage second = Runtime(now.AddSeconds(1));
        AgentBatch batch = new(1, Guid.CreateVersion7(), now, [first, second]);
        byte[] payload = AgentBatchCodec.Serialize(batch);
        Assert.IsTrue(AgentBatchCodec.TryRead(payload, out AgentBatch? decoded));
        Assert.IsNotNull(decoded);
        Assert.AreEqual(batch.BatchId, decoded.BatchId);
        Assert.AreEqual(first, decoded.Items[0]);
        Assert.AreEqual(second, decoded.Items[1]);
        Assert.AreSequenceEqual(payload, AgentBatchCodec.Serialize(decoded));
    }

    [TestMethod]
    public void Codec_RejectsUnknownFieldsVersionsKindsAndDuplicateMessageIds()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRuntimeMessage item = Runtime(now);
        AgentBatch valid = new(1, Guid.CreateVersion7(), now, [item]);
        byte[]? payload = AgentBatchCodec.Serialize(valid);
        JsonObject? json = JsonNode.Parse(payload)!.AsObject();
        json["extra"] = "not understood";
        Assert.IsFalse(AgentBatchCodec.TryRead(Encoding.UTF8.GetBytes(json.ToJsonString()), out _));
        json.Remove("extra");
        json["schemaVersion"] = 2;
        Assert.IsFalse(AgentBatchCodec.TryRead(Encoding.UTF8.GetBytes(json.ToJsonString()), out _));
        Assert.Throws<ArgumentException>(() => AgentBatchCodec.Serialize(valid with { Items = [item, item] }));
        Assert.Throws<ArgumentException>(() => AgentBatchCodec.Serialize(valid with { Items = [item with { Kind = "unknown" }] }));
        string repeatedProperty = Encoding.UTF8.GetString(payload).Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1", StringComparison.Ordinal);
        Assert.IsFalse(AgentBatchCodec.TryRead(Encoding.UTF8.GetBytes(repeatedProperty), out _));
        string repeatedItemProperty = Encoding.UTF8.GetString(payload).Replace("\"kind\":\"agent.runtime.v1\"", "\"kind\":\"agent.runtime.v1\",\"kind\":\"agent.runtime.v1\"", StringComparison.Ordinal);
        Assert.AreNotEqual(Encoding.UTF8.GetString(payload), repeatedItemProperty);
        Assert.IsFalse(AgentBatchCodec.TryRead(Encoding.UTF8.GetBytes(repeatedItemProperty), out _));
    }

    [TestMethod]
    public void Codec_RejectsOversizedInvalidAndNonUtcContent()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentRuntimeMessage item = Runtime(now);
        AgentBatch batch = new(1, Guid.CreateVersion7(), now, [item]);
        Assert.IsFalse(AgentBatchCodec.TryRead(new byte[AgentBatchCodec.MaximumBytes + 1], out _));
        Assert.IsFalse(AgentBatchCodec.TryRead("{"u8, out _));
        Assert.Throws<ArgumentException>(() => AgentBatchCodec.Serialize(batch with { EnqueuedAt = now.ToOffset(TimeSpan.FromHours(1)) }));
        Assert.Throws<ArgumentException>(() => AgentBatchCodec.Serialize(batch with { Items = [item with { OperatingSystem = new string('x', 257) }] }));
        Assert.Throws<ArgumentException>(() => AgentBatchCodec.Serialize(batch with { Items = [item with { RuntimeVersion = "x\ny" }] }));
        Assert.Throws<ArgumentException>(() => AgentBatchCodec.Serialize(batch with { Items = [] }));
        AgentBatch many = batch with { Items = Enumerable.Range(0, AgentBatchCodec.MaximumItems + 1).Select(_ => Runtime(now)).ToArray() };
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(many, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.IsFalse(AgentBatchCodec.TryRead(raw, out _));
    }

    [TestMethod]
    public void LogValidationMatchesTheEncodedSizeLimitAndChecksMessageIdentity()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentLogRecord log = new(Guid.CreateVersion7(), now, new string('x', 65_000), null, null, null, null, null);
        AgentLogRecord[] records = [.. Enumerable.Range(0, 16).Select(_ => log with { MessageId = Guid.CreateVersion7() }),
            log with { Content = "漢字\n\"\\" }];
        AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
            Guid.CreateVersion7(), AgentLogSourceKind.TextFile, "host", 1, records);
        int remainingBytes = AgentBatchCodec.MaximumBytes - AgentLogBatchCodec.Serialize(batch).Length;
        records[^1] = records[^1] with { Content = records[^1].Content + new string('x', remainingBytes) };
        Assert.HasCount(AgentBatchCodec.MaximumBytes, AgentLogBatchCodec.Serialize(batch));
        Assert.IsTrue(AgentLogBatchCodec.TryValidate(batch));

        records[^1] = records[^1] with { Content = records[^1].Content + "x" };
        Assert.IsFalse(AgentLogBatchCodec.TryValidate(batch));
        Assert.IsFalse(AgentLogBatchCodec.TryValidate(batch with { Items = [log, log] }));
        Assert.IsFalse(AgentLogBatchCodec.TryValidate(null));
    }

    private static AgentRuntimeMessage Runtime(DateTimeOffset at) =>
        new(Guid.CreateVersion7(), AgentBatchCodec.RuntimeKind, at, "Example OS", "X64", ".NET 10");
}
