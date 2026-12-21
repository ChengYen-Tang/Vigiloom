using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application;

namespace Vigiloom.Observability.Tests.Fixtures;

internal sealed class RecordingCandidateObserver : ICandidateObserver
{
    internal HashSet<string> Observed { get; } = new(StringComparer.Ordinal);

    public Task<CandidateObservation> ObserveAsync(string serviceKey, string environment,
        string displayName, CancellationToken token, string? serviceNamespace = null)
    {
        Observed.Add(serviceKey);
        return Task.FromResult(serviceKey == "pending" ? CandidateObservation.Recorded : CandidateObservation.AlreadyApproved);
    }
}
