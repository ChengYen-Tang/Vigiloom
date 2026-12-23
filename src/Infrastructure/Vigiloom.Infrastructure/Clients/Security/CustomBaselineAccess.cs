using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Intelligence;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class CustomBaselineAccess(IHttpClientFactory clients)
{
    private const string Root = "internal/v1/intelligence/custom-baselines/";

    public Task<CustomBaselineStageResult> SaveAsync(Guid? sourceId, string? expectedVersion, BaselineCheck input, Guid actorId, CancellationToken token) =>
        SendAsync<CustomBaselineStageResult>(Root + "stage", new { SourceId = sourceId, ExpectedVersion = expectedVersion, Check = input, ActorId = actorId }, token);
    public Task<BaselineCheck?> ReadAsync(Guid sourceId, Guid revisionId, CancellationToken token) =>
        ReadAsync<BaselineCheck>(Root + $"{sourceId:D}/revisions/{revisionId:D}", token);
    public Task<CustomBaselineDraft?> ReadDraftAsync(Guid sourceId, Guid revisionId, CancellationToken token) =>
        ReadAsync<CustomBaselineDraft>(Root + $"{sourceId:D}/revisions/{revisionId:D}/draft", token);
    public async Task<IReadOnlyDictionary<Guid, BaselineCheck>> ReadVersionsAsync(Guid sourceId, IReadOnlyList<Guid> revisionIds, CancellationToken token) =>
        await SendAsync<Dictionary<Guid, BaselineCheck>>(Root + $"{sourceId:D}/versions", revisionIds, token);
    public async Task<int> SourcePageAsync(Guid sourceId, CancellationToken token) =>
        await ReadAsync<int>(Root + $"{sourceId:D}/page", token);
    public async Task<BaselineSourceSnapshot> GetActiveAsync(Guid sourceId, CancellationToken token) =>
        await ReadAsync<BaselineSourceSnapshot>(Root + $"{sourceId:D}/active", token) ?? throw new InvalidOperationException("Security returned no active baseline status.");

    private async Task<T> SendAsync<T>(string path, object body, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync(path, body, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty baseline response.");
    }
    private async Task<T?> ReadAsync<T>(string path, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return default;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security returned an empty baseline response.");
    }
}
