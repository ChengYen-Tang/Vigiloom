using Vigiloom.Infrastructure.Clients.Overview;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Web.Publishing;

/// <summary>Combines resource-owned public policies with the current monitoring state.</summary>
internal sealed class RemotePublicReader(HttpClient client, RemoteNetworkPublicClient network, PublicObservationClient observation)
{
    private const string Root = "internal/v1/publications/";

    public Task<PublishedDevicePolicy?> DevicePolicyAsync(Guid id, CancellationToken token) => GetAsync<PublishedDevicePolicy>($"devices/{id:D}", token);
    public Task<PublishedServicePolicy?> ServicePolicyAsync(Guid id, CancellationToken token) => GetAsync<PublishedServicePolicy>($"services/{id:D}", token);
    private Task<PublishedGroupSummary?> GroupSummaryAsync(Guid id, CancellationToken token) => GetAsync<PublishedGroupSummary>($"groups/{id:D}/summary", token);
    private Task<PublishedGroupPolicy?> GroupPolicyAsync(Guid id, CancellationToken token) => GetAsync<PublishedGroupPolicy>($"groups/{id:D}", token);

    public async Task<PublicPage<PublicGroup>> GroupsAsync(string? search, int page, CancellationToken token)
    {
        PublicPage<PublishedGroupSummary> first = await PageAsync<PublishedGroupSummary>("groups", search, page, null, token);
        PublishedGroupSummary?[] current = await Task.WhenAll(first.Items.Select(x => GroupSummaryAsync(x.Id, token)));
        PublicGroup[] items = first.Items.Zip(current).Where(x => x.Second is not null && x.First.Version == x.Second.Version)
            .Select(x => Map(x.Second!)).ToArray();
        return new(items, page, first.HasMore);
    }

    public async Task<PublicGroup?> GroupAsync(Guid id, CancellationToken token)
    {
        PublishedGroupSummary? first = await GroupSummaryAsync(id, token);
        if (first is null) return null;
        PublishedGroupSummary? current = await GroupSummaryAsync(id, token);
        return current is not null && first.Version == current.Version ? Map(current) : null;
    }

    public async Task<PublicPage<PublicDevice>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken token)
    {
        PublishedGroupPolicy? group = groupId is { } id ? await GroupPolicyAsync(id, token) : null;
        if (groupId is not null && group is null) return new([], page, false);
        PublicPage<PublishedDevicePolicy> first = await PageAsync<PublishedDevicePolicy>("devices", search, page, groupId, token);
        Dictionary<Guid, PublicDevice> statuses = (await network.DevicesAsync(first.Items.Select(item => item.Id).ToArray(), token)).ToDictionary(item => item.Id);
        PublicPage<PublishedDevicePolicy> updated = await PageAsync<PublishedDevicePolicy>("devices", search, page, groupId, token);
        if (groupId is { } selectedGroup && group != await GroupPolicyAsync(selectedGroup, token)) return new([], page, false);
        Dictionary<Guid, PublishedDevicePolicy> currentPolicies = updated.Items.ToDictionary(item => item.Id);
        PublicDevice[] visible = first.Items.Where(item => statuses.ContainsKey(item.Id) && currentPolicies.TryGetValue(item.Id, out PublishedDevicePolicy? current) && item == current)
            .Select(item => statuses[item.Id]).ToArray();
        return new(visible, page, first.HasMore);
    }

    public async Task<PublicDevice?> DeviceAsync(Guid id, CancellationToken token)
    {
        PublishedDevicePolicy? first = await DevicePolicyAsync(id, token);
        if (first is null) return null;
        PublicDevice? result = await network.DeviceAsync(id, token);
        return first == await DevicePolicyAsync(id, token) ? result : null;
    }

    public async Task<PublicPage<PublicService>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken token)
    {
        PublishedGroupPolicy? group = groupId is { } id ? await GroupPolicyAsync(id, token) : null;
        if (groupId is not null && group is null) return new([], page, false);
        PublicPage<PublishedServicePolicy> first = await PageAsync<PublishedServicePolicy>("services", search, page, groupId, token);
        Dictionary<Guid, SourceVersions> versions = await SourceVersionsAsync(first.Items.Select(x => x.Id).ToArray(), token);
        IReadOnlyDictionary<Guid, PublicHealthOverview> states = await ServiceStatusesAsync(first.Items.Select(x => x.Id).ToArray(), token);
        Dictionary<Guid, SourceVersions> currentVersions = await SourceVersionsAsync(first.Items.Select(x => x.Id).ToArray(), token);
        PublicPage<PublishedServicePolicy> current = await PageAsync<PublishedServicePolicy>("services", search, page, groupId, token);
        if (groupId is { } groupKey && group != await GroupPolicyAsync(groupKey, token)) return new([], page, false);
        Dictionary<Guid, PublishedServicePolicy> latest = current.Items.ToDictionary(x => x.Id);
        PublicService[] items = first.Items.Where(x => latest.TryGetValue(x.Id, out PublishedServicePolicy? item) && x == item && states.ContainsKey(x.Id) &&
                versions.TryGetValue(x.Id, out SourceVersions? before) && currentVersions.TryGetValue(x.Id, out SourceVersions? after) && Same(before, after))
            .Select(x => Map(x, states[x.Id])).ToArray();
        return new(items, page, first.HasMore);
    }

    public async Task<PublicService?> ServiceAsync(Guid id, CancellationToken token)
    {
        PublishedServicePolicy? first = await ServicePolicyAsync(id, token);
        if (first is null) return null;
        Dictionary<Guid, SourceVersions> versions = await SourceVersionsAsync([id], token);
        IReadOnlyDictionary<Guid, PublicHealthOverview> states = await ServiceStatusesAsync([id], token);
        Dictionary<Guid, SourceVersions> current = await SourceVersionsAsync([id], token);
        return first == await ServicePolicyAsync(id, token) && states.TryGetValue(id, out PublicHealthOverview? state) && versions.TryGetValue(id, out SourceVersions? before) &&
            current.TryGetValue(id, out SourceVersions? after) && Same(before, after) ? Map(first, state) : null;
    }

    private Task<IReadOnlyDictionary<Guid, PublicHealthOverview>> ServiceStatusesAsync(Guid[] ids, CancellationToken token) =>
        observation.StatusesAsync(ids, token);

    private async Task<Dictionary<Guid, SourceVersions>> SourceVersionsAsync(Guid[] ids, CancellationToken token)
    {
        Dictionary<Guid, PublicObservationVersions> remote = await observation.VersionsAsync(ids, token);
        return remote.ToDictionary(row => row.Key, row => new SourceVersions(row.Key, row.Value.Service, row.Value.Source));
    }

    private static bool Same(SourceVersions before, SourceVersions after) => before.Service.AsSpan().SequenceEqual(after.Service) &&
        before.Source.AsSpan().SequenceEqual(after.Source);
    private sealed record SourceVersions(Guid Id, byte[] Service, byte[] Source);

    private static PublicService Map(PublishedServicePolicy row, PublicHealthOverview status) =>
        new(row.Id, row.Name, status.CollectionStopped || status.SourceRevoked ? "Unknown" : status.Status.State switch
        { ServiceHealthState.Healthy => "Healthy", ServiceHealthState.Degraded => "Degraded", ServiceHealthState.Unhealthy => "Unhealthy", _ => "Unknown" })
        {
            HasPublicHistory = row.PublicSince.HasValue && row.PolicyVersion is PublicationPolicy.ServiceHistoryVersion or PublicationPolicy.ServiceHistoryDetailsVersion,
            HasPublicPeriods = row.PublicSince.HasValue && row.PolicyVersion == PublicationPolicy.ServiceHistoryDetailsVersion
        };

    private static PublicGroup Map(PublishedGroupSummary row) => new(row.Id, row.Name, row.DeviceCount, row.ServiceCount);

    private async Task<PublicPage<T>> PageAsync<T>(string kind, string? search, int page, Guid? groupId, CancellationToken token)
    {
        string url = QueryHelpers.AddQueryString(Root + kind, new Dictionary<string, string?>
        { ["search"] = search, ["page"] = page.ToString(CultureInfo.InvariantCulture), ["groupId"] = groupId?.ToString("D") });
        return await client.GetFromJsonAsync<PublicPage<T>>(url, token) ?? throw new InvalidOperationException("Resource service returned an empty catalog response.");
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync(Root + path, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return default;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token) ?? throw new InvalidOperationException("Resource service returned an empty policy response.");
    }
}
