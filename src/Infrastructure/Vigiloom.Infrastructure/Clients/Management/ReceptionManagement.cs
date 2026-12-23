using System.Net.Http.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Management;

public sealed class ReceptionManagement(HttpClient client)
{
    public async Task<OtlpNetworks> ReadNetworksAsync(CancellationToken token) =>
        await client.GetFromJsonAsync<OtlpNetworks>(OtlpNetworks.Path, token)
            ?? throw new InvalidOperationException("Missing OTLP network settings.");

    public async Task SaveNetworksAsync(UpdateOtlpNetworks update, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PutAsJsonAsync(OtlpNetworks.Path, update, token);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<ReceptionRejectionCount>> RejectionsAsync(CancellationToken token) => await client.GetFromJsonAsync<ReceptionRejectionCount[]>("internal/v1/reception/rejections", token)
            ?? throw new InvalidOperationException("Observation service returned empty rejection summaries.");
}
