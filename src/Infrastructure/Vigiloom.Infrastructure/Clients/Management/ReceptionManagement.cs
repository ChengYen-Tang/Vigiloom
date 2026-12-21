using System.Net.Http.Json;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Management;

public sealed class ReceptionManagement(HttpClient client)
{
    public async Task<IReadOnlyList<SourceReceptionSummary>> ListAsync(int page, CancellationToken token) => await client.GetFromJsonAsync<SourceReceptionSummary[]>($"internal/v1/reception?page={page}", token)
            ?? throw new InvalidOperationException("Observation service returned an empty reception overview.");
    public async Task<IReadOnlyList<ReceptionRejectionCount>> RejectionsAsync(CancellationToken token) => await client.GetFromJsonAsync<ReceptionRejectionCount[]>("internal/v1/reception/rejections", token)
            ?? throw new InvalidOperationException("Observation service returned empty rejection summaries.");
}
