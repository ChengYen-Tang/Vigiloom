using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Web.Client.Services;

internal sealed class BrowserWorkspaceOverviewClient(HttpClient client) : IWorkspaceOverviewClient
{
    public async Task<WorkspaceOverview?> GetAsync(CancellationToken cancellationToken = default, Guid? groupId = null)
    {
        string path = groupId is Guid group ? $"api/v1/workspace/overview?groupId={group:D}" : "api/v1/workspace/overview";
        using HttpResponseMessage response = await client.GetAsync(path, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WorkspaceOverview>(cancellationToken: cancellationToken)
            ?? throw new HttpRequestException("Empty workspace overview response.");
    }
}
