using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Resources;
using Vigiloom.Operations.Application.Timeline;

namespace Vigiloom.Operations;

internal static class TimelineEndpoints
{
    internal static void MapTimelineEndpoints(this WebApplication app)
    {
        app.MapGet("/internal/v1/events/security-count", (DateTimeOffset from, DateTimeOffset until, Guid? groupId,
            HttpContext context, TimelineReader reader, IHttpClientFactory clients, CancellationToken token) =>
            ReadAsync(new(from, until, groupId) { SecurityOnly = true, ExcludeSelf = groupId is null },
                context, reader, clients, token, countOnly: true));
        app.MapGet("/internal/v1/events", (DateTimeOffset from, DateTimeOffset until, Guid? groupId, string? source,
            int? page, bool? excludeSelf, bool? securityOnly, bool? recovered, Guid? resourceId, string? search, HttpContext context, TimelineReader reader, IHttpClientFactory clients, CancellationToken token) =>
        {
            EventTimelineQuery query = new(from, until, groupId, source, page ?? 1)
            {
                ExcludeSelf = groupId is null && excludeSelf == true,
                SecurityOnly = securityOnly == true,
                Recovered = recovered,
                ResourceId = resourceId,
                Search = search
            };
            return ReadAsync(query, context, reader, clients, token, countOnly: false);
        });
    }

    private static async Task<IResult> ReadAsync(EventTimelineQuery query, HttpContext context,
        TimelineReader reader, IHttpClientFactory clients, CancellationToken token, bool countOnly)
    {
        Guid? groupId = query.GroupId;
        if (!TimelineReader.Valid(query)) return Results.BadRequest();
        GroupMembers? members = null;
        if (groupId.HasValue || query.ExcludeSelf)
        {
            try
            {
                string path = groupId is Guid id ? $"internal/v1/groups/{id:D}/members" : "internal/v1/groups/self/members";
                using HttpResponseMessage response = await clients.CreateClient("Resources").GetAsync(path, token);
                if (response.StatusCode == HttpStatusCode.NotFound) members = new(groupId ?? Guid.Empty, [], []);
                else if (!response.IsSuccessStatusCode) return Results.StatusCode(503);
                else members = await response.Content.ReadFromJsonAsync<GroupMembers>(cancellationToken: token);
                if (members is null || groupId is Guid requested && members.GroupId != requested) return Results.StatusCode(503);
            }
            catch (HttpRequestException) { return Results.StatusCode(503); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Results.StatusCode(503); }
            catch (System.Text.Json.JsonException) { return Results.StatusCode(503); }
        }
        context.Response.Headers.CacheControl = "no-store";
        if (countOnly) return Results.Ok(await reader.CountSecurityAsync(query, members, token));
        return Results.Ok(await reader.GetAsync(query, members, token));
    }
}
