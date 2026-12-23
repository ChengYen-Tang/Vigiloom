using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Observability.Application;

namespace Vigiloom.Observability;

/// <summary>Registers known internal services through the resource service's trusted endpoint.</summary>
internal sealed class SelfCandidateObserver(HttpClient resources) : ICandidateObserver
{
    public async Task<CandidateObservation> ObserveAsync(string serviceKey, string environment,
        string displayName, CancellationToken token, string? serviceNamespace = null)
    {
        using HttpResponseMessage response = await resources.PostAsJsonAsync("internal/v1/self-services/register",
            new ApplicationObservation(serviceKey, environment, displayName, serviceNamespace ?? ""), token);
        if (response.StatusCode == HttpStatusCode.BadRequest) return CandidateObservation.SourceUnavailable;
        response.EnsureSuccessStatusCode();
        return CandidateObservation.AlreadyApproved;
    }
}
