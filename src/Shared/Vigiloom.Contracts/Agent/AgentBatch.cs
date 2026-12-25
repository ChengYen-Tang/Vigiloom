using System.Text.Json;

namespace Vigiloom.Contracts.Agent;

/// <summary>Version 1 accepts only Agent runtime observations, in the original message order.</summary>
public sealed record AgentBatch(int SchemaVersion, Guid BatchId, DateTimeOffset EnqueuedAt, IReadOnlyList<AgentRuntimeMessage> Items);

/// <summary>An observation of the actual Agent runtime, not an assertion that individual collectors are supported.</summary>
public sealed record AgentRuntimeMessage(Guid MessageId, string Kind, DateTimeOffset OccurredAt,
    string OperatingSystem, string Architecture, string RuntimeVersion);

/// <summary>Bounds and validates the uncompressed, immutable wire representation.</summary>
public static class AgentBatchCodec
{
    public const int SchemaVersion = 1;
    public const int MaximumBytes = 1024 * 1024;
    public const int MaximumItems = 1000;
    public const string RuntimeKind = "agent.runtime.v1";
    private static readonly JsonSerializerOptions Options = AgentBatchJson.CreateOptions<AgentRuntimeMessage>();

    /// <summary>Identifies canonical batches without parsing items. The selected codec still validates the entire payload.</summary>
    public static int? ReadLeadingSchemaVersion(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) return null;
        try
        {
            Utf8JsonReader reader = new(bytes);
            return reader.Read() && reader.TokenType == JsonTokenType.StartObject &&
                reader.Read() && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("schemaVersion"u8) &&
                reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int version)
                ? version : null;
        }
        catch (JsonException) { return null; }
    }

    public static byte[] Serialize(AgentBatch batch)
    {
        if (!IsValid(batch)) throw new ArgumentException("Invalid Agent batch.", nameof(batch));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(batch, Options);
        return bytes.Length <= MaximumBytes ? bytes : throw new ArgumentException("Agent batch exceeds its uncompressed size limit.", nameof(batch));
    }

    public static bool TryRead(ReadOnlySpan<byte> bytes, out AgentBatch? batch)
    {
        batch = null;
        if (bytes.Length is < 1 or > MaximumBytes) return false;
        try
        {
            AgentBatch? decoded = JsonSerializer.Deserialize<AgentBatch>(bytes, Options);
            if (!IsValid(decoded)) return false;
            batch = decoded;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsValid(AgentBatch? batch)
    {
        if (batch is null || batch.SchemaVersion != SchemaVersion || batch.BatchId.Version != 7 ||
            batch.EnqueuedAt == default || batch.EnqueuedAt.Offset != TimeSpan.Zero ||
            batch.Items is not { Count: > 0 and <= MaximumItems }) return false;
        HashSet<Guid> ids = new(batch.Items.Count);
        foreach (AgentRuntimeMessage? item in batch.Items)
        {
            if (item is null || item.MessageId.Version != 7 || !ids.Add(item.MessageId) || item.Kind != RuntimeKind ||
                item.OccurredAt == default || item.OccurredAt.Offset != TimeSpan.Zero ||
                !ValidText(item.OperatingSystem, 256) || !ValidText(item.Architecture, 32) || !ValidText(item.RuntimeVersion, 128))
                return false;
        }
        return true;
    }

    private static bool ValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !TextValidation.ContainsControl(value);

}
