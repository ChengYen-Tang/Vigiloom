using System.Globalization;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Notifications;

namespace Vigiloom.Infrastructure.Clients.Platform;

public sealed class OperationsNotificationReader(RemoteNotificationReader remote) : INotificationReader
{
    public Task<NotificationPage> GetRecentAsync(NotificationQuery query, CancellationToken token) =>
        ReadAsync<NotificationPage>("notifications", query, token);

    public Task<AlertEpisodePage> GetEpisodesAsync(NotificationQuery query, CancellationToken token) =>
        ReadAsync<AlertEpisodePage>("alerts", query, token);

    private Task<T> ReadAsync<T>(string category, NotificationQuery query, CancellationToken token) where T : notnull
    {
        if (query.Page is < 1 or > 1000 || query.Source is { Length: > 64 } || query.Start > query.End)
            throw new ArgumentOutOfRangeException(nameof(query));
        return remote.ReadAsync<T>(category, query, token);
    }
}

public sealed class RemoteNotificationReader(HttpClient client)
{
    public async Task<T> ReadAsync<T>(string category, NotificationQuery query, CancellationToken token) where T : notnull
    {
        string path = QueryHelpers.AddQueryString($"internal/v1/history/{category}", new Dictionary<string, string?>
        {
            ["page"] = query.Page.ToString(CultureInfo.InvariantCulture), ["source"] = query.Source,
            ["start"] = query.Start?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["end"] = query.End?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        });
        return await client.GetFromJsonAsync<T>(path, token)
            ?? throw new InvalidOperationException("Operations service returned an empty notification page.");
    }
}
