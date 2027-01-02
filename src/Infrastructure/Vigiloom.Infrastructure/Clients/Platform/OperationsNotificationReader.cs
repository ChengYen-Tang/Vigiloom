using System.Globalization;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Workspace;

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
    public async Task<MonitoringChange[]> PingChangesAsync(MonitoringChangeQuery query, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/history/ping-changes", query, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<MonitoringChange[]>(token) ?? throw new InvalidOperationException("Missing Ping changes.");
    }

    public async Task<AlertTrendPoint[]> GetTrendAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString("internal/v1/history/alert-trend", new Dictionary<string, string?>
        {
            ["start"] = start.ToString("O", CultureInfo.InvariantCulture),
            ["end"] = end.ToString("O", CultureInfo.InvariantCulture)
        });
        try
        {
            return await client.GetFromJsonAsync<AlertTrendPoint[]>(path, token)
                ?? throw new InvalidOperationException("Operations service returned an empty alert trend.");
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // During a rolling deployment an older Operations instance only exposes episode pages.
            DateOnly earliest = DateOnly.FromDateTime(start.UtcDateTime);
            DateOnly latest = DateOnly.FromDateTime(end.AddTicks(-1).UtcDateTime);
            HashSet<(string, Guid)> seen = [];
            List<AlertTrendPoint> points = [];
            for (int page = 1; page <= 1000; page++)
            {
                AlertEpisodePage result = await ReadAsync<AlertEpisodePage>("alerts", new(page, Start: earliest, End: latest), token);
                foreach (AlertEpisode item in result.Items)
                    if (item.Source is "ping" or "service-health" && item.OpenedAt >= start && item.OpenedAt < end &&
                        seen.Add((item.Source, item.Id)))
                        points.Add(new(item.ResourceId, item.Source == "ping", item.OpenedAt));
                if (!result.HasMore || result.Items.Count == 0) break;
            }
            return points.ToArray();
        }
    }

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
