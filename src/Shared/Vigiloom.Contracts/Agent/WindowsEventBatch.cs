using System.Text.Json;

namespace Vigiloom.Contracts.Agent;

/// <summary>Self-contained HTTP coding. The durable queue and the receipt digest use the original schema 3 bytes.</summary>
public static class WindowsEventBatch
{
    public const string Coding = "vigiloom-events-v1";
    private static readonly JsonSerializerOptions Options = AgentBatchJson.CreateOptions<AgentLogRecord>(AgentLogBatchCodec.MaximumItems);
    private sealed record Envelope(AgentLogBatch Batch, string[] Patterns, int[] Slots);

    public static byte[]? Pack(AgentLogBatch batch, ReadOnlySpan<byte> original)
    {
        if (batch.SourceKind != AgentLogSourceKind.WindowsEvent || batch.Items.Count < 2) return null;
        AgentLogRecord[] items = batch.Items.ToArray();
        Dictionary<string, int> patterns = new(StringComparer.Ordinal);
        int[] slots = new int[items.Length];
        int packed = 0;
        for (int i = 0; i < items.Length; i++)
        {
            if (!WindowsEventLayout.TrySplit(items[i].Content, out WindowsEventLayout split)) continue;
            if (!patterns.TryGetValue(split.Pattern, out int slot))
                patterns.Add(split.Pattern, slot = patterns.Count + 1);
            slots[i] = slot;
            items[i] = items[i] with { Content = split.Values };
            packed++;
        }
        // Pass through pre-upgrade queue entries with a different JSON spelling.
        if (packed <= patterns.Count || !original.SequenceEqual(AgentLogBatchCodec.Serialize(batch))) return null;
        Envelope envelope = new(batch with { Items = items }, patterns.Keys.ToArray(), slots);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Options);
        return bytes.Length < original.Length ? bytes : null;
    }

    public static byte[]? Unpack(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > AgentBatchCodec.MaximumBytes) return null;
        try
        {
            Envelope? envelope = JsonSerializer.Deserialize<Envelope>(bytes, Options);
            if (envelope is not { Batch: { SourceKind: AgentLogSourceKind.WindowsEvent, Items: not null } batch,
                Patterns: { Length: > 0 and <= AgentLogBatchCodec.MaximumItems }, Slots: not null }
                || envelope.Slots.Length != batch.Items.Count || envelope.Patterns.Length > batch.Items.Count) return null;
            AgentLogRecord[] items = batch.Items.ToArray();
            int remaining = AgentBatchCodec.MaximumBytes;
            for (int i = 0; i < items.Length; i++)
            {
                int slot = envelope.Slots[i];
                if (slot < 0 || slot > envelope.Patterns.Length || items[i].Content is null) return null;
                if (slot != 0)
                {
                    if (envelope.Patterns[slot - 1] is not string pattern || items[i].Gap is not null) return null;
                    items[i] = items[i] with { Content = WindowsEventLayout.Expand(pattern, items[i].Content) };
                }
                remaining -= items[i].Content.Length;
                if (remaining < 0) return null;
            }
            return AgentLogBatchCodec.Serialize(batch with { Items = items });
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }
}
