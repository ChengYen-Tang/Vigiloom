using System.Text.Json;

namespace Vigiloom.Security.Application.Detection.Correlation;

internal static class CorrelationTestEvidence
{
    internal static bool Matches(string json, SigmaCorrelationEntry correlation)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("BasePath", out JsonElement path) && path.GetString() == correlation.Plan.BaseRule.Source.Path &&
                root.TryGetProperty("BaseSha256", out JsonElement digest) && digest.GetString() == correlation.Plan.BaseRule.Source.Sha256 &&
                root.TryGetProperty("MaximumLatenessSeconds", out JsonElement late) && late.GetInt32() == (int)CorrelationEventStore.MaximumLateness.TotalSeconds &&
                root.TryGetProperty("MaximumFutureSkewSeconds", out JsonElement skew) && skew.GetInt32() == (int)CorrelationEventStore.MaximumFutureSkew.TotalSeconds;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            return false;
        }
    }
}
