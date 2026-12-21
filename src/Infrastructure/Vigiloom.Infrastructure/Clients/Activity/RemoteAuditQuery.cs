using System.Globalization;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Infrastructure.Clients.Activity;

public sealed class RemoteAuditQuery(HttpClient client)
{
    public async Task<OperationAuditPage> ReadAsync(string category, OperationAuditQuery query, CancellationToken token)
    {
        string path = QueryHelpers.AddQueryString($"internal/v1/audit/{category}", new Dictionary<string, string?>
        {
            ["from"] = query.From.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = query.To.ToString("O", CultureInfo.InvariantCulture),
            ["page"] = query.Page.ToString(CultureInfo.InvariantCulture)
        });
        return await client.GetFromJsonAsync<OperationAuditPage>(path, token)
            ?? throw new InvalidOperationException("Operations service returned an empty audit page.");
    }
}
