using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Web.Operations;

/// <summary>Uses the Operations-owned policy after the service is configured.</summary>
internal sealed class AuditRetentionAccess(HttpClient client)
{

    public async Task<AuditRetentionSnapshot> GetAsync(CancellationToken token)
    {
        return await client.GetFromJsonAsync<AuditRetentionSnapshot>("internal/v1/history/retention", token)
            ?? throw new InvalidOperationException("Missing audit retention policy.");
    }

    public async Task<AuditRetentionPreview?> PreviewAsync(AuditRetentionPreviewRequest input, Guid actor, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/history/retention/preview", new RetentionPreviewChange(actor, input), token);
        if (response.StatusCode == HttpStatusCode.Conflict) return null;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid audit retention preview.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AuditRetentionPreview>(cancellationToken: token)
            ?? throw new InvalidOperationException("Missing audit retention preview.");
    }

    public async Task<AuditRetentionSnapshot?> UpdateAsync(AuditRetentionInput input, Guid actor, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PutAsJsonAsync("internal/v1/history/retention", new RetentionChange(actor, input), token);
        if (response.StatusCode == HttpStatusCode.Conflict) return null;
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid audit retention update.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AuditRetentionSnapshot>(cancellationToken: token)
            ?? throw new InvalidOperationException("Missing audit retention result.");
    }
}
