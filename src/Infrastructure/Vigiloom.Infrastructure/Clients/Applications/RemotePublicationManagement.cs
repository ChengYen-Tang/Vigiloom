using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Infrastructure.Clients.Applications;

public sealed class RemotePublicationManagement(HttpClient client)
{
    private const string Root = "internal/v1/publication-management/";

    public Task<PublicationSettings?> GetAsync(string kind, Guid id, CancellationToken token) => GetAsync<PublicationSettings>($"{kind}/{id:D}", token);
    public Task<PublicationSaveResult> SaveAsync(string kind, Guid id, PublicationChange input, Guid actor, CancellationToken token) =>
        SendAsync<PublicationChange, PublicationSaveResult>(HttpMethod.Put, $"{kind}/{id:D}", input, actor, token);

    private async Task<T?> GetAsync<T>(string path, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync(Root + path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return default;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token) ?? throw new InvalidOperationException("The resource service returned an empty response.");
    }

    private async Task<TOutput> SendAsync<TInput, TOutput>(HttpMethod method, string path, TInput input, Guid actor, CancellationToken token)
    {
        using HttpRequestMessage request = new(method, Root + path) { Content = JsonContent.Create(new PublicationManagementRequest<TInput>(input, actor)) };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TOutput>(cancellationToken: token) ?? throw new InvalidOperationException("The resource service returned an empty response.");
    }
}
