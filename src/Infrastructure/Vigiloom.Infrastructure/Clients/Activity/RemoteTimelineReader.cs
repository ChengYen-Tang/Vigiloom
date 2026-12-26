using System.Globalization;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Infrastructure.Clients.Activity;

public sealed class RemoteTimelineReader(HttpClient client)
{
    public async Task RecordAsync(OperationAudit entry, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/audit/event-access", entry, token);
        response.EnsureSuccessStatusCode();
    }
    public async Task<int> GetSecurityCountAsync(DateTimeOffset from, DateTimeOffset until, Guid? groupId, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString("internal/v1/events/security-count", new Dictionary<string, string?>
        {
            ["from"] = from.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["until"] = until.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["groupId"] = groupId?.ToString("D")
        });
        try
        {
            return await client.GetFromJsonAsync<int>(path, token);
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Older Operations instances expose the timeline but not its compact count.
            EventTimelinePage page = await GetAsync(new(from, until, groupId)
                { SecurityOnly = true, ExcludeSelf = groupId is null }, token);
            return page.HasMore || page.LimitReached ? 51 : page.Items.Count;
        }
    }

    public async Task<EventTimelinePage> GetAsync(EventTimelineQuery query, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString("internal/v1/events", new Dictionary<string, string?>
        {
            ["from"] = query.From.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["until"] = query.Until.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["groupId"] = query.GroupId?.ToString("D"), ["source"] = query.Source,
            ["page"] = query.Page.ToString(CultureInfo.InvariantCulture), ["excludeSelf"] = query.ExcludeSelf ? "true" : null,
            ["recovered"] = query.Recovered?.ToString(), ["securityOnly"] = query.SecurityOnly ? "true" : null, ["resourceId"] = query.ResourceId?.ToString("D"), ["search"] = query.Search
        });
        return await client.GetFromJsonAsync<EventTimelinePage>(path, token)
            ?? throw new InvalidOperationException("Operations service returned an empty timeline.");
    }
}
