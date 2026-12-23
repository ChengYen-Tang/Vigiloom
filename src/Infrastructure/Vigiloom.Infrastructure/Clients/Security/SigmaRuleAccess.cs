using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Intelligence;

namespace Vigiloom.Infrastructure.Clients.Security;

public sealed class SigmaRuleAccess(IHttpClientFactory clients)
{
    public Task<SigmaDetectionRulePage> GetAsync(string? cursor, CancellationToken token) =>
        ReadAsync<SigmaDetectionRulePage>(cursor is null ? "internal/v1/sigma/rules" : QueryHelpers.AddQueryString("internal/v1/sigma/rules", "cursor", cursor), token);
    public Task<SigmaRuleStatePage> GetStatesAsync(int page, CancellationToken token) =>
        ReadAsync<SigmaRuleStatePage>($"internal/v1/sigma/states?page={page}", token);
    public async Task<(SigmaRuleTestStatus Status, SigmaRuleTestResponse? Result)> TestAsync(SigmaRuleTestRequest input, Guid actor, CancellationToken token)
    {
        TestResult response = await SendAsync<TestResult>(HttpMethod.Post, "tests", input, actor, token);
        return (response.Status, response.Result);
    }
    public Task<SigmaRuleChangeStatus> SetAsync(SigmaRuleStateRequest input, Guid actor, CancellationToken token) =>
        SendAsync<SigmaRuleChangeStatus>(HttpMethod.Put, "state", input, actor, token);

    private async Task<T> ReadAsync<T>(string path, CancellationToken token)
    {
        using HttpResponseMessage response = await clients.CreateClient("security").GetAsync(path, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid Sigma query.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token) ?? throw new InvalidOperationException("Security returned an empty Sigma response.");
    }
    private async Task<T> SendAsync<T>(HttpMethod method, string path, object input, Guid actor, CancellationToken token)
    {
        using HttpRequestMessage request = new(method, "internal/v1/sigma/" + path) { Content = JsonContent.Create(new { Input = input, ActorId = actor }) };
        using HttpResponseMessage response = await clients.CreateClient("security").SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new ArgumentException("Invalid Sigma request.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token) ?? throw new InvalidOperationException("Security returned an empty Sigma result.");
    }
    private sealed record TestResult(SigmaRuleTestStatus Status, SigmaRuleTestResponse? Result);
}
