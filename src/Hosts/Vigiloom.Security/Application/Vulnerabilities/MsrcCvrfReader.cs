using System.Text.Json;
using System.Globalization;
using Vigiloom.Contracts;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal sealed record MsrcRemediation(string ProductId, string? Description, string? FixedBuild, string? Supersedence, string? Subtype);
internal readonly record struct MsrcProductStatus(string ProductId, int Type);
internal readonly record struct MsrcSeverity(string ProductId, string Value);
internal sealed record MsrcAdvisory(string Cve, bool HasUnscopedStatus, IReadOnlyList<MsrcProductStatus> ProductStatuses, IReadOnlyList<MsrcRemediation> Remediations, bool HasCustomerActionNotice = false,
    IReadOnlyList<MsrcSeverity>? Severities = null, AdvisoryText? Overview = null);
internal sealed record MsrcDocument(string Id, DateTimeOffset ModifiedAt, bool HasVulnerabilitySection, IReadOnlyDictionary<string, string> Products, IReadOnlySet<string> AmbiguousProductIds, IReadOnlySet<string> DuplicateAdvisoryIds, IReadOnlyList<MsrcAdvisory> Advisories);

/// <summary>Reads bounded MSRC CVRF vendor-fix evidence; this does not determine local applicability or update installation.</summary>
internal static class MsrcCvrfReader
{
    internal static MsrcDocument Read(ReadOnlyMemory<byte> json, int maximumBytes, int maximumRecords, string? overviewFor = null)
    {
        if (maximumBytes <= 0 || maximumRecords <= 0 || json.Length == 0 || json.Length > maximumBytes)
            throw new InvalidDataException("MSRC document exceeds its configured bounds.");
        try
        {
            Utf8JsonReader reader = new(json.Span, new JsonReaderOptions { MaxDepth = 32 });
            Stack<HashSet<string>>? properties = new();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject) properties.Push(new(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) properties.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName && !properties.Peek().Add(reader.GetString()!)) throw Invalid();
            }
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            JsonElement root = document.RootElement;
            string id = RequiredText(root.GetProperty("DocumentTracking").GetProperty("Identification").GetProperty("ID"), "Value", 64);
            string? release = RequiredText(root.GetProperty("DocumentTracking"), "CurrentReleaseDate", 64);
            if (!DateTimeOffset.TryParse(release, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset modified)) throw Invalid();
            Dictionary<string, string>? products = new(StringComparer.Ordinal);
            HashSet<string> ambiguous = new(StringComparer.Ordinal);
            JsonElement tree = root.GetProperty("ProductTree");
            Stack<JsonElement> pending = new();
            pending.Push(tree.GetProperty("Branch"));
            if (tree.TryGetProperty("FullProductName", out JsonElement fullProducts)) pending.Push(fullProducts);
            while (pending.TryPop(out JsonElement item))
            {
                if (item.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement child in item.EnumerateArray()) pending.Push(child);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    if (item.TryGetProperty("ProductID", out _))
                    {
                        string? key = RequiredText(item, "ProductID", 128);
                        string name = RequiredText(item, "Value", 512);
                        if (products.TryGetValue(key, out string? existing)) { if (existing != name) ambiguous.Add(key); }
                        else products[key] = name;
                        if (products.Count > maximumRecords) throw Invalid();
                    }
                    if (item.TryGetProperty("Items", out JsonElement children)) pending.Push(children);
                }
                else throw Invalid();
            }
            List<MsrcAdvisory> advisories = new();
            HashSet<string>? cves = new(StringComparer.Ordinal);
            HashSet<string> duplicates = new(StringComparer.Ordinal);
            int count = 0;
            bool hasVulnerabilities = root.TryGetProperty("Vulnerability", out JsonElement vulnerabilityArray);
            if (hasVulnerabilities && vulnerabilityArray.ValueKind != JsonValueKind.Array) throw Invalid();
            foreach (JsonElement vulnerability in hasVulnerabilities ? vulnerabilityArray.EnumerateArray() : Enumerable.Empty<JsonElement>())
            {
                string? cve = OptionalText(vulnerability, "CVE", 64);
                if (cve is null) continue;
                if (!cves.Add(cve)) duplicates.Add(cve);
                List<MsrcProductStatus> statuses = new();
                bool actionNotice = vulnerability.TryGetProperty("Notes", out JsonElement notes) && notes.ValueKind == JsonValueKind.Array &&
                    notes.EnumerateArray().Any(note => note.ValueKind == JsonValueKind.Object &&
                        note.TryGetProperty("Type", out JsonElement kind) && kind.ValueKind == JsonValueKind.Number && kind.TryGetInt32(out int number) && number == 6 &&
                        note.TryGetProperty("Title", out JsonElement title) && title.ValueKind == JsonValueKind.String && title.GetString() == "Customer Action Required" &&
                        note.TryGetProperty("Value", out JsonElement answer) && answer.ValueKind == JsonValueKind.String &&
                        string.Equals(answer.GetString(), "Yes", StringComparison.OrdinalIgnoreCase));
                bool unscoped = false;
                if (vulnerability.TryGetProperty("ProductStatuses", out JsonElement productStatuses) && productStatuses.ValueKind != JsonValueKind.Null)
                    foreach (JsonElement status in productStatuses.EnumerateArray())
                    {
                        int statusType = status.GetProperty("Type").GetInt32();
                        if (!status.TryGetProperty("ProductID", out JsonElement productIds) || productIds.ValueKind == JsonValueKind.Null)
                        { unscoped = true; continue; }
                        if (productIds.GetArrayLength() == 0) unscoped = true;
                        foreach (JsonElement product in productIds.EnumerateArray())
                        {
                            string? productId = Text(product, 128);
                            if (!products.ContainsKey(productId) || ++count > maximumRecords) throw Invalid();
                            statuses.Add(new(productId, statusType));
                        }
                    }
                List<MsrcRemediation> fixes = new();
                if (vulnerability.TryGetProperty("Remediations", out JsonElement remediations) && remediations.ValueKind != JsonValueKind.Null)
                    foreach (JsonElement remediation in remediations.EnumerateArray())
                    {
                        if (!remediation.TryGetProperty("Type", out JsonElement type) || type.GetInt32() != 2) continue;
                        string? kb = remediation.TryGetProperty("Description", out JsonElement description) && description.ValueKind == JsonValueKind.Object
                            ? OptionalText(description, "Value", 256) : null;
                        string? build = OptionalTrimmedText(remediation, "FixedBuild", 128);
                        string? supersedence = OptionalMultiline(remediation, "Supercedence", 8192);
                        string? subtype = OptionalText(remediation, "SubType", 256);
                        foreach (JsonElement product in remediation.GetProperty("ProductID").EnumerateArray())
                        {
                            string? productId = Text(product, 128);
                            if (!products.ContainsKey(productId) || ++count > maximumRecords) throw Invalid();
                            fixes.Add(new(productId, kb, build, supersedence, subtype));
                        }
                    }
                List<MsrcSeverity> severities = new();
                if (vulnerability.TryGetProperty("Threats", out JsonElement threats) && threats.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement threat in threats.EnumerateArray())
                    {
                        if (threat.ValueKind != JsonValueKind.Object || !threat.TryGetProperty("Type", out JsonElement type) ||
                            !type.TryGetInt32(out int threatType) || threatType != 3 ||
                            !threat.TryGetProperty("Description", out JsonElement description) || description.ValueKind != JsonValueKind.Object ||
                            !description.TryGetProperty("Value", out JsonElement value) || value.ValueKind != JsonValueKind.String ||
                            !threat.TryGetProperty("ProductID", out JsonElement productIds) || productIds.ValueKind != JsonValueKind.Array) continue;
                        string? severity = value.GetString();
                        if (severity is not ("Critical" or "Important" or "Moderate" or "Low")) continue;
                        foreach (JsonElement product in productIds.EnumerateArray())
                        {
                            string? productId = Text(product, 128);
                            if (!products.ContainsKey(productId) || ++count > maximumRecords) throw Invalid();
                            severities.Add(new(productId, severity));
                        }
                    }
                if (++count > maximumRecords) throw Invalid();
                advisories.Add(new(cve, unscoped, statuses, fixes, actionNotice, severities,
                    cve == overviewFor ? AdvisoryText.Microsoft(vulnerability) : null));
            }
            return new(id, modified, hasVulnerabilities, products, ambiguous, duplicates, advisories);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new InvalidDataException("Invalid MSRC CVRF document.", error); }
    }

    private static string RequiredText(JsonElement value, string property, int limit) => Text(value.GetProperty(property), limit);
    private static string? OptionalText(JsonElement value, string property, int limit)
    {
        if (!value.TryGetProperty(property, out JsonElement field) || field.ValueKind == JsonValueKind.Null) return null;
        return field.ValueKind == JsonValueKind.String && field.GetString() == "" ? null : Text(field, limit);
    }
    private static string? OptionalMultiline(JsonElement value, string property, int limit)
    {
        if (!value.TryGetProperty(property, out JsonElement field) || field.ValueKind == JsonValueKind.Null) return null;
        string? text = field.GetString();
        if (text is { Length: > 0 } && text.Length > limit) throw Invalid();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text.Length <= limit && !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? text : throw Invalid();
    }
    private static string? OptionalTrimmedText(JsonElement value, string property, int limit)
    {
        if (!value.TryGetProperty(property, out JsonElement field) || field.ValueKind == JsonValueKind.Null) return null;
        string? raw = field.GetString();
        if (raw is null || raw.Length > limit) throw Invalid();
        string text = raw.Trim();
        if (text.Length == 0) return null;
        return TextValidation.ContainsControl(text) ? throw Invalid() : text;
    }
    private static string Text(JsonElement value, int limit)
    {
        string? text = value.GetString();
        return text is { Length: > 0 } && text.Length <= limit && !TextValidation.ContainsControl(text) ? text : throw Invalid();
    }
    private static InvalidDataException Invalid() => new("Invalid MSRC CVRF document.");
}
