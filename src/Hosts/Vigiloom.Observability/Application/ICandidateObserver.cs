using Vigiloom.Contracts.Services;

namespace Vigiloom.Observability.Application;

public interface ICandidateObserver
{
    Task<CandidateObservation> ObserveAsync(string serviceKey, string environment, string displayName, CancellationToken token, string? serviceNamespace = null);
}

public enum CandidateObservation { Recorded, AlreadyApproved, SourceUnavailable, CapacityReached, Busy }
