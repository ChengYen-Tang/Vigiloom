using System.Globalization;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Web.Operations;

internal sealed class AuditQueryReader(RemoteAuditQuery remote)
{
    private Task<OperationAuditPage> ReadAsync(string category, OperationAuditQuery query,
        CancellationToken token)
    {
        if (!OperationAuditQueryValidation.Valid(query)) throw new ArgumentException("Invalid audit query.");
        return remote.ReadAsync(category, query, token);
    }

    public Task<OperationAuditPage> QueryAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("general", query, token);
    public Task<OperationAuditPage> QueryPingAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("ping-settings", query, token);
    public Task<OperationAuditPage> QueryAuditRetentionAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("audit-retention", query, token);
    public Task<OperationAuditPage> QueryHostMetricRetentionAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("host-retention", query, token);
    public Task<OperationAuditPage> QueryTelemetryRetentionAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("telemetry-retention", query, token);
    public Task<OperationAuditPage> QueryAgentReplayAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("agent-replay", query, token);
    public Task<OperationAuditPage> QueryAgentInboxAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("agent-inbox", query, token);
    public Task<OperationAuditPage> QueryAgentPackagesAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("agent-packages", query, token);
    public Task<OperationAuditPage> QueryAgentRegistrationAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("agent-registration", query, token);
    public Task<OperationAuditPage> QueryServiceApprovalsAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("service-approvals", query, token);
    public Task<OperationAuditPage> QueryServiceSourcesAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("service-sources", query, token);
    public Task<OperationAuditPage> QueryGroupsAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("groups", query, token);
    public Task<OperationAuditPage> QueryPublicationsAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("publication", query, token);
    public Task<OperationAuditPage> QueryInstancePoliciesAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("instance-policies", query, token);
    public Task<OperationAuditPage> QueryServiceInstancesAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("service-instances", query, token);
    public Task<OperationAuditPage> QueryServiceCollectionsAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("service-collections", query, token);
    public Task<OperationAuditPage> QueryLogQuotaAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("log-quota", query, token);
    public Task<OperationAuditPage> QueryTraceQuotaAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("trace-quota", query, token);
    public Task<OperationAuditPage> QueryCollectorsAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("collectors", query, token);
    public Task<OperationAuditPage> QueryHealthTargetsAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("health-targets", query, token);
    public Task<OperationAuditPage> QueryHealthNetworkPoliciesAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("health-network-policies", query, token);
    public Task<OperationAuditPage> QueryIntelligenceAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("intelligence", query, token);
    public Task<OperationAuditPage> QueryLineAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("line", query, token);
    public Task<OperationAuditPage> QueryEventTimelineAsync(OperationAuditQuery query, CancellationToken token) => ReadAsync("event-timeline", query, token);
}

internal sealed class RemoteAuditQuery(HttpClient client)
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

