using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Intelligence;

namespace Vigiloom.Security.Application.Detection;

internal sealed record SigmaRuleObservation(SigmaSourceRule Source, SigmaMatch Result);
internal sealed record SigmaEventEvaluation(SigmaSnapshot Snapshot, Guid AgentId, Guid MessageId,
    IReadOnlyList<SigmaRuleObservation> Rules);

/// <summary>Decodes each retained event once and evaluates only the selected rule revision.</summary>
internal static class SigmaEvaluator
{
    internal static SigmaEventEvaluation Evaluate(SigmaRuleSet ruleSet, HostLogEntry log, CancellationToken token = default,
        IReadOnlyDictionary<string, IReadOnlyList<SigmaRuleException>>? exceptions = null, bool includeNonMatches = true)
    {
        if (ruleSet.Snapshot.Availability != SigmaAvailability.Ready)
            return new(ruleSet.Snapshot, log.AgentId, log.MessageId, []);

        HostEvent decoded = HostEventDecoder.Decode(log);
        List<SigmaRuleObservation> results = new(includeNonMatches ? ruleSet.Rules.Count : 0);
        foreach (SigmaCompiledEntry entry in ruleSet.Rules)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<SigmaRuleException>? localExceptions = null;
            exceptions?.TryGetValue(entry.Source.Path, out localExceptions);
            SigmaMatch result = SigmaExceptions.Apply(entry.Rule.Match(decoded), decoded, localExceptions);
            if (includeNonMatches || result != SigmaMatch.No) results.Add(new(entry.Source, result));
        }
        return new(ruleSet.Snapshot, log.AgentId, log.MessageId, results);
    }
}
