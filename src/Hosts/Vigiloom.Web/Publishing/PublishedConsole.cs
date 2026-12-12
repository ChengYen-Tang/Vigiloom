using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

internal static class PublishedConsole
{
    public static async Task<T[]> ReadAllAsync<T>(Func<int, CancellationToken, Task<PublicPage<T>>> read,
        Func<T, Guid> identify, CancellationToken token)
    {
        Dictionary<Guid, T> items = [];
        for (int page = 1; page <= PublicReader.MaximumPage; page++)
        {
            PublicPage<T> result = await read(page, token);
            foreach (T item in result.Items) items.TryAdd(identify(item), item);
            if (!result.HasMore) return items.Values.ToArray();
        }
        throw new InvalidOperationException("The published directory exceeds the supported page range.");
    }

    public static string HistoryLink(string path, Guid id, string? kind = null) => QueryHelpers.AddQueryString(path,
        new Dictionary<string, string?> { ["history"] = id.ToString("D"), ["kind"] = kind });

    public static string Tone(string state) => state switch
    {
        "Operational" or "Healthy" => "good",
        "Unavailable" or "Unhealthy" => "bad",
        "Degraded" => "warn",
        _ => "neutral"
    };
}
