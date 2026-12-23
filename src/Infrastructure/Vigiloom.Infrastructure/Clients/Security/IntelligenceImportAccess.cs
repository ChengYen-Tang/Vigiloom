using Vigiloom.Contracts.Intelligence;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class IntelligenceImportAccess(IHttpClientFactory clients)
{
    public async Task<KevOfflineImportResult> ImportAsync(Guid sourceId, Stream input, Guid actorId, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"internal/v1/intelligence/sources/{sourceId:D}/offline-import?actorId={actorId:D}");
        request.Content = new StreamContent(input);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using HttpResponseMessage response = await clients.CreateClient("security").SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<KevOfflineImportResult>(cancellationToken: token);
    }
}
