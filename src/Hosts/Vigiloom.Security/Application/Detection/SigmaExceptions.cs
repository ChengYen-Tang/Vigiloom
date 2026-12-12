using Vigiloom.Contracts.Intelligence;
using System.Text.Json;

namespace Vigiloom.Security.Application.Detection;

/// <summary>Applies local exact-value exclusions only to positively matched, decoded events.</summary>
public static class SigmaExceptions
{
    internal static bool Valid(IReadOnlyList<SigmaRuleException>? items) => SigmaRuleValidation.ValidExceptions(items);

    public static bool TryRead(string evidence, out IReadOnlyList<SigmaRuleException> exceptions)
    {
        exceptions = [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(evidence);
            if (document.RootElement.ValueKind == JsonValueKind.Array) return true;
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!document.RootElement.TryGetProperty("Exceptions", out JsonElement value)) return true;
            SigmaRuleException[]? parsed = value.Deserialize<SigmaRuleException[]>();
            if (parsed is null || !Valid(parsed)) return false;
            exceptions = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static SigmaMatch Apply(SigmaMatch match, HostEvent log, IReadOnlyList<SigmaRuleException>? items)
    {
        if (match != SigmaMatch.Yes || log.Status != HostEventStatus.Ready || items is null) return match;
        foreach (SigmaRuleException? item in items)
            if (log.Fields.TryGetValue(item.Field, out List<string>? values) &&
                values.Any(value => string.Equals(value, item.Value, StringComparison.OrdinalIgnoreCase)))
                return SigmaMatch.No;
        return match;
    }
}
