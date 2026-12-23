using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Infrastructure.Clients.Resources;

public sealed class RemoteServiceMembership(HttpClient client) : IServiceMembership
{
    private const string Root = "internal/v1/group-management";
    public Task<ServiceGroupLinkPage> ListGroupsAsync(Guid serviceId, int page, CancellationToken token) =>
        GetAsync<ServiceGroupLinkPage>($"{Root}/service/{serviceId:D}?page={page}", token);

    public Task<GroupServicePage> ListAsync(Guid? groupId, bool ungrouped, bool? member, string? search, int page, CancellationToken token, bool excludeSelf = false, bool archived = false) =>
        GetAsync<GroupServicePage>(QueryHelpers.AddQueryString($"{Root}/services", new Dictionary<string, string?>
        {
            ["groupId"] = groupId?.ToString("D"), ["ungrouped"] = ungrouped.ToString(), ["member"] = member?.ToString(),
            ["search"] = search, ["page"] = page.ToString(), ["excludeSelf"] = excludeSelf.ToString(), ["archived"] = archived ? "true" : null
        }), token);

    public Task<GroupServiceOverviewPage> ListForOverviewAsync(Guid? groupId, int page, CancellationToken token) =>
        GetAsync<GroupServiceOverviewPage>(QueryHelpers.AddQueryString($"{Root}/services", new Dictionary<string, string?>
        {
            ["groupId"] = groupId?.ToString("D"), ["ungrouped"] = "false", ["member"] = groupId.HasValue ? "true" : null,
            ["page"] = page.ToString(), ["excludeSelf"] = groupId.HasValue ? null : "true", ["overview"] = "true"
        }), token);

    public async Task<GroupResult> ChangeAsync(Guid id, GroupMembershipChange change, Guid actor, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PutAsJsonAsync($"{Root}/{id:D}/services", new GroupMembersRequest(change, actor), token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GroupResult>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resource service returned an empty response.");
    }

    private async Task<T> GetAsync<T>(string uri, CancellationToken token) =>
        await client.GetFromJsonAsync<T>(uri, token) ?? throw new InvalidOperationException("Resource service returned an empty response.");
}
