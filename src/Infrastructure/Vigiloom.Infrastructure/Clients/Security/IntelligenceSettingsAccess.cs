using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Intelligence;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class IntelligenceSettingsAccess(IHttpClientFactory clients)
{

    public Task<IntelligencePolicyResult> UpdateAsync(Guid sourceId, IntelligencePolicyUpdate input, Guid actor, CancellationToken token) =>
        SendAsync<IntelligencePolicyResult>(HttpMethod.Put, sourceId, "policy", input, actor, token);
    public Task<AdvisoryCredentialResult> UpdateAsync(Guid sourceId, AdvisoryCredentialUpdate input, Guid actor, CancellationToken token) =>
        SendAsync<AdvisoryCredentialResult>(HttpMethod.Put, sourceId, "advisory-credential", input, actor, token);
    public Task<AdvisoryRecoveryResult> AbandonAsync(Guid sourceId, AdvisoryImportRecoveryRequest input, Guid actor, CancellationToken token) =>
        SendAsync<AdvisoryRecoveryResult>(HttpMethod.Post, sourceId, "advisory-recovery", input, actor, token);

    private async Task<TResult> SendAsync<TResult>(HttpMethod method, Guid sourceId, string action, object input, Guid actor, CancellationToken token)
    {
        using HttpRequestMessage request = new(method, $"internal/v1/intelligence/sources/{sourceId:D}/{action}")
        { Content = JsonContent.Create(new { Input = input, ActorId = actor }) };
        using HttpResponseMessage response = await clients.CreateClient("security").SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid intelligence settings.");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TResult>(cancellationToken: token))!;
    }
}
