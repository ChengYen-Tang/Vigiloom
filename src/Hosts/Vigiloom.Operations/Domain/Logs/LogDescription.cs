using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Operations.Domain.Logs;

/// <summary>Searchable presentation fields. Never replaces the Agent record used by security and replay checks.</summary>
internal sealed record LogDescription(string Summary, string? Channel = null, string? User = null, string? Process = null)
{
    private static readonly XNamespace Events = "http://schemas.microsoft.com/win/2004/08/events/event";

    internal static LogDescription Read(AgentLogSourceKind kind, string content, string? provider, long? eventId,
        List<HostLogField>? details = null)
    {
        if (kind == AgentLogSourceKind.TextFile) return new(Clip(content, 240));
        string fallback = Clip($"{provider ?? kind.ToString()} {eventId}".TrimEnd(), 240);
        if (content.Length == 0) return new(fallback);
        try
        {
            Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
            void Add(string key, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                values.TryAdd(key, value);
                details?.Add(new(key, value));
            }

            if (kind == AgentLogSourceKind.Journal)
            {
                using JsonDocument document = JsonDocument.Parse(content);
                foreach (JsonElement field in document.RootElement.EnumerateArray())
                {
                    if (!field.TryGetProperty("Encoding", out JsonElement encoding) || !encoding.ValueEquals("utf8") ||
                        !field.TryGetProperty("Value", out JsonElement value) || value.GetString() is not string text) continue;
                    int index = text.IndexOf('=');
                    if (index > 0) Add(text[..index], text[(index + 1)..]);
                }
                return new(Clip(values.GetValueOrDefault("MESSAGE") ?? fallback, 240),
                    Limit(values.GetValueOrDefault("_SYSTEMD_UNIT") ?? values.GetValueOrDefault("_SYSTEMD_USER_UNIT"), 512),
                    Limit(values.GetValueOrDefault("_UID"), 256),
                    Limit(values.GetValueOrDefault("_COMM") ?? values.GetValueOrDefault("_EXE"), 512));
            }

            using StringReader input = new(content);
            using XmlReader reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = AgentLogBatchCodec.MaximumContentCharacters
            });
            XElement root = XElement.Load(reader);
            if (root.Name != Events + "Event" || root.Element(Events + "System") is not XElement system) return new(fallback);
            string? channel = system.Element(Events + "Channel")?.Value;
            Add("Channel", channel);
            Add("Provider", provider);
            Add("EventID", system.Element(Events + "EventID")?.Value);
            Add("Computer", system.Element(Events + "Computer")?.Value);
            Add("EventRecordID", system.Element(Events + "EventRecordID")?.Value);
            string? message = root.Element(Events + "RenderingInfo")?.Element(Events + "Message")?.Value;
            Add("Message", message);
            string? first = null;
            foreach (XElement field in root.Element(Events + "EventData")?.Elements(Events + "Data") ?? [])
            {
                string name = field.Attribute("Name")?.Value ?? "Data";
                Add(name, field.Value);
                if (first is null && !string.IsNullOrWhiteSpace(field.Value) && field.Value != "-")
                    first = name == "Data" ? field.Value : $"{name} = {field.Value}";
            }
            foreach (XElement field in root.Element(Events + "UserData")?.Descendants().Where(x => !x.HasElements) ?? [])
            {
                Add(field.Name.LocalName, field.Value);
                if (first is null && !string.IsNullOrWhiteSpace(field.Value)) first = field.Value;
            }
            string? process = values.GetValueOrDefault("Image") ?? values.GetValueOrDefault("NewProcessName") ?? values.GetValueOrDefault("ProcessName");
            string? account = values.GetValueOrDefault("User") ?? values.GetValueOrDefault("TargetUserName") ?? values.GetValueOrDefault("SubjectUserName");
            if (string.IsNullOrWhiteSpace(message))
            {
                string? target = values.GetValueOrDefault("TargetFilename") ?? values.GetValueOrDefault("TargetObject") ??
                    values.GetValueOrDefault("QueryName") ?? values.GetValueOrDefault("DestinationIp");
                message = process is not null && target is not null ? $"{process} → {target}" :
                    process ?? target ?? values.GetValueOrDefault("Message") ?? first ?? fallback;
            }
            return new(Clip(message, 240), Limit(channel, 512), Limit(account, 256), Limit(process, 512));
        }
        catch (Exception error) when (error is JsonException or XmlException or InvalidOperationException)
        {
            details?.Clear();
            return new(fallback);
        }
    }

    private static string? Limit(string? text, int length) => text is null ? null : Clip(text, length);
    private static string Clip(string text, int length) => text.Length <= length ? text :
        string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[length - 2]) ? length - 2 : length - 1), "…");
}
