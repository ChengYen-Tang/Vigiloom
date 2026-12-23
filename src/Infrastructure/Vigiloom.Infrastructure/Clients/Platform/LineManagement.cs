using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Infrastructure.Clients.Platform;

public sealed class LineManagement(RemoteLine remote)
{
    public Task<LineChannelView> GetAsync(CancellationToken token) => remote.GetAsync(token);
    public Task<bool> SaveAsync(LineChannelUpdate input, Guid actor, CancellationToken token) => remote.SaveAsync(input, actor, token);
    public Task<bool> SetGroupAsync(Guid id, string? name, bool approved, Guid actor, CancellationToken token) => remote.SetGroupAsync(id, name, approved, actor, token);
    public Task<Guid?> EnqueueTestAsync(Guid id, CancellationToken token) => remote.EnqueueTestAsync(id, token);
    public Task<IReadOnlyList<LineDeliverySummary>> GetRecentAsync(CancellationToken token) => remote.GetRecentAsync(token);
    public Task<LineDeliveryView?> GetDeliveryAsync(Guid id, CancellationToken token) => remote.GetDeliveryAsync(id, token);
}

public sealed class RemoteLine(HttpClient client)
{
    public async Task<LineChannelView> GetAsync(CancellationToken token)
    {
        LineChannelInfo result = await client.GetFromJsonAsync<LineChannelInfo>("internal/v1/line/", token)
            ?? throw new InvalidOperationException("Operations service returned an empty LINE configuration.");
        return new(result.Enabled, result.HasAccessToken, result.HasChannelSecret,
            result.Groups.Select(group => new LineGroupView(group.Id, group.ExternalId, group.Name, group.Approved, group.LastSeenAt)).ToArray(), result.AggregationSeconds);
    }
    public Task<bool> SaveAsync(LineChannelUpdate input, Guid actor, CancellationToken token) =>
        PutAsync("internal/v1/line/", new LineChannelChange(actor, input.Enabled, input.AccessToken, input.ChannelSecret, input.AggregationSeconds), token);
    public Task<bool> SetGroupAsync(Guid id, string? name, bool approved, Guid actor, CancellationToken token) =>
        PutAsync($"internal/v1/line/groups/{id:D}", new LineGroupChange(actor, name, approved), token);
    private async Task<bool> PutAsync<T>(string path, T input, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PutAsJsonAsync(path, input, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }
    public async Task<Guid?> EnqueueTestAsync(Guid id, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsync($"internal/v1/line/groups/{id:D}/test", null, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) return null;
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<LineTestDelivery>(cancellationToken: token)
            ?? throw new InvalidOperationException("Operations service returned an empty LINE delivery.")).Id;
    }
    public async Task<IReadOnlyList<LineDeliverySummary>> GetRecentAsync(CancellationToken token)
    {
        LineDeliveryInfoSummary[] rows = await client.GetFromJsonAsync<LineDeliveryInfoSummary[]>("internal/v1/line/deliveries", token)
            ?? throw new InvalidOperationException("Operations service returned empty LINE deliveries.");
        return rows.Select(item => new LineDeliverySummary(item.Id, item.GroupName, item.Status, item.FailureCode, item.CreatedAt, item.IsTest,
            item.FirstAttemptAt, item.CompletedAt, item.Message)).ToArray();
    }
    public async Task<LineDeliveryView?> GetDeliveryAsync(Guid id, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"internal/v1/line/deliveries/{id:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        LineDeliveryInfo item = await response.Content.ReadFromJsonAsync<LineDeliveryInfo>(cancellationToken: token)
            ?? throw new InvalidOperationException("Operations service returned an empty LINE delivery.");
        return new(item.Id, item.Status, item.FailureCode, item.CreatedAt, item.CompletedAt);
    }
}
