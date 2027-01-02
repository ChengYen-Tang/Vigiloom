using System.Text.Json.Serialization;

namespace Vigiloom.Web.Client.Components;

internal sealed record ChartData(long[] Times, double?[] Values, double?[]? Comparison,
    string? Label, string? ComparisonLabel, string Color, string ComparisonColor, bool Symbols, bool Legend);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ChartData))]
internal sealed partial class ChartJson : JsonSerializerContext;
