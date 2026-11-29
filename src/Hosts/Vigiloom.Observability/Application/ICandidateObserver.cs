using Vigiloom.Contracts.Services;

namespace Vigiloom.Observability.Application;

public interface ICandidateObserver
{
    Task<CandidateObservation> ObserveAsync(AuthenticatedSource source, string serviceKey, string environment, string displayName, CancellationToken token, string? serviceNamespace = null);
    Task<CandidateObservation> ObserveAsync(Guid sourceId, string serviceKey, string environment, string displayName, CancellationToken token, string? serviceNamespace = null);
}

public enum CandidateObservation { Recorded, AlreadyApproved, SourceUnavailable, CapacityReached, Busy }
