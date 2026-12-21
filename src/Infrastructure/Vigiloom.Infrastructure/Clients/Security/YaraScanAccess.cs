using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Security;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class YaraScanAccess(IServiceProvider services, IHttpClientFactory clients)
{
    private const string Root = "internal/v1/yara-scans";

    public Task<YaraRule[]?> RulesAsync(CancellationToken token) =>
        clients.CreateClient("security").GetFromJsonAsync<YaraRule[]>($"{Root}/rules", token);

    public Task<YaraRule?> RuleAsync(Guid id, CancellationToken token) =>
        clients.CreateClient("security").GetFromJsonAsync<YaraRule>($"{Root}/rules/{id:D}", token);

    public Task<YaraScope[]?> ScopesAsync(Guid device, CancellationToken token) =>
        clients.CreateClient("security").GetFromJsonAsync<YaraScope[]>($"{Root}/devices/{device:D}/scopes", token);

    public async Task<bool> SaveAsync(YaraRuleInput input, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync($"{Root}/rules", input, token);
        return Saved(response);
    }

    public async Task<bool> DeleteAsync(Guid id, string version, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").DeleteAsync($"{Root}/rules/{id:D}?version={Uri.EscapeDataString(version)}", token);
        return Saved(response);
    }

    public async Task<bool> BindAsync(Guid device, YaraBinding input, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync($"{Root}/devices/{device:D}/scopes", input, token);
        return Saved(response);
    }

    private static bool Saved(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        EnsureValid(response);
        return true;
    }

    public async Task<string> PreviewAsync(string source, CancellationToken token)
    {
        if (!PublicRule(source)) throw new ArgumentException("Use a public GitHub raw rule file.");
        using HttpResponseMessage response = await clients.CreateClient("yara-public").GetAsync(source, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await response.Content.LoadIntoBufferAsync(262144, deadline.Token);
        string rules = await response.Content.ReadAsStringAsync(deadline.Token);
        return rules.Length is > 0 and <= 65536 ? rules : throw new ArgumentException("Invalid rule size.");
    }

    public static bool PublicRule(string? source) =>
        source is { Length: <= 1024 } && Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) &&
        uri is { Scheme: "https", Host: "raw.githubusercontent.com", IsDefaultPort: true, UserInfo: "", Query: "", Fragment: "" } &&
        uri.Segments.Length >= 5 && Path.GetExtension(uri.AbsolutePath) is ".yar" or ".yara";

    public async Task<YaraScanJob?> QuickAsync(Guid device, Guid id, string path, bool directory, Guid actor, CancellationToken token)
    {
        InventoryOwner? owner = await services.GetRequiredService<IAgentOwnerResolver>().ResolveAsync(device, token);
        if (owner is null) return null;
        YaraQuickScan command = new(new(owner.AgentId, owner.DeviceId, owner.DeviceGeneration), id, path, directory, actor);
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync($"{Root}/quick", command, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureValid(response);
        return await response.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token);
    }

    public async Task<YaraScanJob?> CreateAsync(Guid deviceId, YaraScanRequest request, Guid actor, CancellationToken token)
    {
        InventoryOwner? owner = await services.GetRequiredService<IAgentOwnerResolver>().ResolveAsync(deviceId, token);
        if (owner is null) return null;
        YaraCreateCommand command = new(new RegisteredAgentIdentity(owner.AgentId, owner.DeviceId, owner.DeviceGeneration), request, actor);
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsJsonAsync("internal/v1/yara-scans/create", command, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureValid(response);
        return await response.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security service returned an empty scan.");
    }

    public async Task<IReadOnlyList<YaraScanJob>> ListAsync(Guid deviceId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync($"internal/v1/yara-scans/devices/{deviceId:D}", token);
        EnsureValid(response);
        return await response.Content.ReadFromJsonAsync<YaraScanJob[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("Security service returned an empty list.");
    }

    public async Task<YaraScanJob?> GetAsync(Guid deviceId, Guid scanId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync($"internal/v1/yara-scans/devices/{deviceId:D}/{scanId:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureValid(response);
        return await response.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token);
    }

    public async Task<bool> CancelAsync(Guid deviceId, Guid scanId, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").PostAsync($"internal/v1/yara-scans/devices/{deviceId:D}/{scanId:D}/cancel", null, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        EnsureValid(response);
        return true;
    }

    private static void EnsureValid(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid scan request.");
        response.EnsureSuccessStatusCode();
    }
}
