using Microsoft.AspNetCore.DataProtection;
using Vigiloom.Infrastructure.Security;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Infrastructure.Clients.Resources;

public sealed class RemoteDeviceManagement(HttpClient client, IDataProtectionProvider? keys = null) : IDeviceManagement
{
    private const string Root = "internal/v1/device-management";

    public Task<DevicePage> ListAsync(string? search, string? sort, bool descending, bool archived, int page, CancellationToken token, Guid? groupId = null, bool excludeSelf = false) =>
        GetRequiredAsync<DevicePage>(QueryHelpers.AddQueryString(Root + "/", new Dictionary<string, string?>
        {
            ["search"] = search, ["sort"] = sort, ["descending"] = descending.ToString(),
            ["archived"] = archived.ToString(), ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["groupId"] = groupId?.ToString("D"), ["excludeSelf"] = excludeSelf ? "true" : null
        }), token);

    public Task<DevicePage> ListForOverviewAsync(int page, CancellationToken token, Guid? groupId = null, bool excludeSelf = false) =>
        GetRequiredAsync<DevicePage>(OverviewPath(page, groupId, excludeSelf), token);

    public Task<DeviceOverviewPage> ReadMonitoringOverviewAsync(int page, CancellationToken token, Guid? groupId = null, bool excludeSelf = false) =>
        GetRequiredAsync<DeviceOverviewPage>(OverviewPath(page, groupId, excludeSelf) + "&summary=true", token);

    private static string OverviewPath(int page, Guid? groupId, bool excludeSelf) =>
        groupId is { } id ? $"{Root}/overview/groups/{id:D}?page={page}" : $"{Root}/overview?page={page}&excludeSelf={excludeSelf}";

    public async Task<DeviceDetails?> GetAsync(Guid id, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync($"{Root}/{id:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return await ReadAsync<DeviceDetails>(response, token);
    }

    public Task<IReadOnlyList<DeviceDetails>> FindAddressMatchesAsync(string address, Guid? excludeId, CancellationToken token) =>
        FindAddressMatchesAsync([address], excludeId, token);

    public async Task<IReadOnlyList<DeviceDetails>> FindAddressMatchesAsync(IEnumerable<string> addresses, Guid? excludeId, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync($"{Root}/address-matches", new AddressMatchesRequest(addresses.ToArray(), excludeId), token);
        return await ReadAsync<DeviceDetails[]>(response, token);
    }

    public Task<DeviceResult> CreateAsync(DeviceInput input, Guid actor, CancellationToken token) =>
        SendAsync(HttpMethod.Post, Root + "/", Write(input, actor, Guid.Empty), token);

    public Task<DeviceResult> UpdateAsync(Guid id, DeviceInput input, Guid actor, CancellationToken token) =>
        SendAsync(HttpMethod.Put, $"{Root}/{id:D}", Write(input, actor, id), token);

    private DeviceWriteRequest Write(DeviceInput input, Guid actor, Guid id) =>
        input.Esxi is null ? new(input, actor) : new(input with { Esxi = null }, actor,
            EsxiCredentials.Seal(keys ?? throw new InvalidOperationException("Device key ring unavailable."),
                id, input.Address ?? "", input.Esxi));

    public Task<DeviceResult> SetArchivedAsync(Guid id, bool archive, string? expectedVersion, Guid actor, CancellationToken token) =>
        SendAsync(HttpMethod.Post, $"{Root}/{id:D}/archive", new DeviceArchiveRequest(archive, expectedVersion, actor), token);

    private async Task<DeviceResult> SendAsync<T>(HttpMethod method, string uri, T value, CancellationToken token)
    {
        using HttpRequestMessage request = new(method, uri) { Content = JsonContent.Create(value) };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        return await ReadAsync<DeviceResult>(response, token);
    }

    public async Task<DeviceResultStatus> DeleteAsync(Guid id, string? version, Guid actor, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Delete, $"{Root}/{id:D}")
            { Content = JsonContent.Create(new DeviceDeleteRequest(version, actor)) };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        return await ReadAsync<DeviceResultStatus>(response, token);
    }

    private async Task<T> GetRequiredAsync<T>(string uri, CancellationToken token) =>
        await client.GetFromJsonAsync<T>(uri, token) ?? throw new InvalidOperationException("Resource service returned an empty response.");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidOperationException("Resource service returned an empty response.");
    }
}
