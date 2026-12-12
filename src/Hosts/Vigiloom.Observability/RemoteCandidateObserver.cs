using System.Net.Http.Json;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Resources;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability;

/// <summary>Sends observed application identities to the resource-owned candidate registry.</summary>
internal sealed class RemoteCandidateObserver(HttpClient client, IDbContextFactory<ServiceObservabilityDbContext> contexts) : ICandidateObserver
{
    public async Task<CandidateObservation> ObserveAsync(AuthenticatedSource source, string serviceKey, string environment,
        string displayName, CancellationToken token, string? serviceNamespace = null)
    {
        if (source.Version is not { Length: 8 }) return CandidateObservation.SourceUnavailable;
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        (string? key, string environmentName, byte[] namespaceBytes) = DiscoveryKey(serviceKey, environment, displayName, serviceNamespace);
        DiscoveryBindingStatus binding = await ServiceReceptionAuthorization.ReadForDiscoveryAsync(db.Database.GetDbConnection(),
            transaction.GetDbTransaction(), source, key, environmentName, namespaceBytes, token);
        if (binding == DiscoveryBindingStatus.SourceUnavailable)
            return CandidateObservation.SourceUnavailable;

        // A positive local match can bypass discovery. The telemetry write transaction still checks approval and source version.
        CandidateObservation result = binding == DiscoveryBindingStatus.Known
            ? CandidateObservation.AlreadyApproved
            : await ObserveAsync(source.SourceId, serviceKey, environment, displayName, token, serviceNamespace);
        await transaction.CommitAsync(token);
        return result;
    }

    private static (string? Key, string Environment, byte[] NamespaceBytes) DiscoveryKey(string serviceKey,
        string environment, string displayName, string? serviceNamespace)
    {
        try
        {
            string key = ServiceCandidate.ValidText(serviceKey, 128, nameof(serviceKey));
            string environmentName = ServiceCandidate.ValidText(environment, 64, nameof(environment));
            _ = ServiceCandidate.ValidText(displayName, 128, nameof(displayName));
            return (key, environmentName, Encoding.Unicode.GetBytes(ServiceCandidate.ValidNamespace(serviceNamespace)));
        }
        catch (ArgumentException) { return (null, "", []); }
    }

    public async Task<CandidateObservation> ObserveAsync(Guid sourceId, string serviceKey, string environment,
        string displayName, CancellationToken token, string? serviceNamespace = null)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/application-candidates/observe",
            new ApplicationObservation(sourceId, serviceKey, environment, displayName, serviceNamespace ?? ""), token);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return CandidateObservation.Busy;
        response.EnsureSuccessStatusCode();
        ApplicationObservationStatus status = await response.Content.ReadFromJsonAsync<ApplicationObservationStatus>(cancellationToken: token);
        return status switch
        {
            ApplicationObservationStatus.Recorded => CandidateObservation.Recorded,
            ApplicationObservationStatus.AlreadyApproved => CandidateObservation.AlreadyApproved,
            ApplicationObservationStatus.CapacityReached => CandidateObservation.CapacityReached,
            _ => throw new InvalidOperationException("Unknown application discovery response.")
        };
    }
}
