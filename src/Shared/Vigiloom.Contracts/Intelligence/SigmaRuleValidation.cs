using System.Text;
using System.Text.Json;

namespace Vigiloom.Contracts.Intelligence;

public sealed record SigmaRuleCursor(Guid SourceId, Guid RevisionId, string ActivationVersion, string AfterPath);

public static class SigmaRuleValidation
{
    public const int MaximumSamples = 20;
    public static bool Valid(SigmaRuleTestRequest? request) => request is not null &&
        !string.IsNullOrWhiteSpace(request.Path) && request.Path.Length <= 512 &&
        request.Samples is { Count: >= 2 and <= MaximumSamples } &&
        request.Samples.All(x => x is not null && x.AgentId.Version == 7 && x.MessageId.Version == 7 && Enum.IsDefined(x.Expected)) &&
        request.Samples.Select(x => (x.AgentId, x.MessageId)).Distinct().Count() == request.Samples.Count && ValidExceptions(request.Exceptions);
    public static bool Valid(SigmaRuleStateRequest? request) => request is not null && request.SourceId.Version == 7 &&
        !string.IsNullOrWhiteSpace(request.Path) && request.Path.Length <= 512 && request.ExpectedVersion is { Length: <= 32 } &&
        (!request.Enabled || request.TestId is { Version: 7 });
    public static bool ValidExceptions(IReadOnlyList<SigmaRuleException>? items) => items is null ||
        items.Count <= 20 && items.All(x => x is not null && !string.IsNullOrWhiteSpace(x.Field) &&
            x.Field.Length <= 128 && !string.IsNullOrWhiteSpace(x.Value) && x.Value.Length <= 1024);
    public static bool ValidCursor(string? cursor) => cursor is null || TryReadCursor(cursor, out _);
    public static bool TryReadCursor(string value, out SigmaRuleCursor? cursor)
    {
        cursor = null;
        if (value.Length is < 1 or > 2048) return false;
        try
        {
            cursor = JsonSerializer.Deserialize<SigmaRuleCursor>(Convert.FromBase64String(value));
            return cursor is { SourceId.Version: 7, RevisionId.Version: 7, ActivationVersion.Length: > 0 and <= 32,
                AfterPath.Length: > 0 and <= 512 };
        }
        catch (Exception error) when (error is FormatException or JsonException or NotSupportedException or DecoderFallbackException)
        { return false; }
    }
}
