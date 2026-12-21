using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Intelligence;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class SigmaEvidenceAccess(IHttpClientFactory clients)
{
    public async Task<SigmaEvidence?> GetAsync(Guid testId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync($"internal/v1/sigma/evidence/{testId:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<SigmaEvidence>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned empty Sigma evidence.");
    }
}
