using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Application.Detection.Correlation;
using Vigiloom.Security.Application.Intelligence.Sigma;

namespace Vigiloom.Security.Application.Detection;

internal sealed record SigmaCompiledEntry(SigmaSourceRule Source, CompiledSigmaRule Rule);
internal sealed record SigmaCorrelationEntry(SigmaSourceRule Source, CorrelationPlan Plan);
internal sealed record SigmaRejectedEntry(SigmaSourceRule Source, string Reason);
internal sealed record SigmaRuleSet(SigmaSnapshot Snapshot, IReadOnlyList<SigmaCompiledEntry> Rules, IReadOnlyList<SigmaRejectedEntry> Rejected)
{
    internal IReadOnlyList<CorrelationCandidate> References { get; init; } = [];
    internal IReadOnlyList<SigmaCorrelationEntry> Correlations { get; init; } = [];
}

/// <summary>Compiles the current attributed source; a changed source cannot yield a partial rule set.</summary>
internal sealed class SigmaRuleSetLoader(ISigmaCatalog catalog)
{
    internal async Task<SigmaRuleSet> LoadSelectedAsync(IReadOnlyCollection<string> paths, CancellationToken token)
    {
        SigmaSnapshot snapshot = await catalog.GetActiveAsync(token);
        if (snapshot.Availability != SigmaAvailability.Ready) return new(snapshot, [], []);
        List<SigmaCompiledEntry> accepted = new(paths.Count);
        List<SigmaRejectedEntry> rejected = new();
        foreach (string[] batch in paths.Distinct(StringComparer.Ordinal).Chunk(ISigmaCatalog.MaximumSelectedRules))
        {
            SigmaSelectedContent contents = await catalog.ReadSelectedRulesAsync(snapshot, batch, token);
            if (contents.Availability == SigmaAvailability.Unavailable) continue;
            if (contents.Availability != SigmaAvailability.Ready)
                return new(snapshot with { Availability = contents.Availability }, [], []);
            foreach (SigmaSourceContent content in contents.Rules)
            {
                token.ThrowIfCancellationRequested();
                if (content.Rule is null || content.Content is null)
                    return new(snapshot with { Availability = SigmaAvailability.Unavailable }, [], []);
                SigmaRuleMetadata metadata = SigmaRuleValidator.Validate(content.Content);
                if (metadata.IsCorrelation)
                {
                    SigmaRuleSet full = await LoadAsync(token);
                    return full.Snapshot == snapshot ? full : new(snapshot with { Availability = SigmaAvailability.SelectionChanged }, [], []);
                }
                SigmaCompileResult compiled = SigmaRuleCompiler.Compile(content.Content, metadata);
                if (compiled.Rule is { } rule) accepted.Add(new(content.Rule, rule));
                else rejected.Add(new(content.Rule, compiled.Error ?? "Unsupported rule."));
            }
        }
        return await catalog.GetActiveAsync(token) == snapshot
            ? new(snapshot, accepted, rejected) : new(snapshot with { Availability = SigmaAvailability.SelectionChanged }, [], []);
    }

    internal async Task<SigmaRuleSet> LoadAsync(CancellationToken token)
    {
        SigmaSnapshot snapshot = await catalog.GetActiveAsync(token);
        if (snapshot.Availability != SigmaAvailability.Ready) return new(snapshot, [], []);
        List<SigmaCompiledEntry> accepted = new();
        List<SigmaRejectedEntry> rejected = new();
        List<CorrelationCandidate> references = new();
        List<(SigmaSourceRule Source, EventCountRule Rule)> correlationSources = new();
        string? cursor = null;
        do
        {
            SigmaSourceContentPage page = await catalog.ReadContentPageAsync(snapshot, cursor, token);
            if (page.Availability != SigmaAvailability.Ready)
                return new(snapshot with { Availability = page.Availability }, [], []);
            foreach (SigmaSourceContent? item in page.Rules)
            {
                token.ThrowIfCancellationRequested();
                if (item.Rule is null || item.Content is null || item.Availability != SigmaAvailability.Ready)
                    return new(snapshot with { Availability = SigmaAvailability.Unavailable }, [], []);
                SigmaRuleMetadata metadata = SigmaRuleValidator.Validate(item.Content);
                if (metadata.IsCorrelation)
                {
                    references.Add(new(metadata.Id, metadata.Name, null));
                    CorrelationCompileResult correlation = CorrelationCompiler.Compile(item.Content, SigmaCorrelationLimits.MaximumWindow);
                    if (correlation.Rule is { } parsed) correlationSources.Add((item.Rule, parsed));
                    else rejected.Add(new(item.Rule, correlation.Error ?? "Unsupported correlation."));
                    continue;
                }
                SigmaCompileResult compiled = SigmaRuleCompiler.Compile(item.Content, metadata);
                SigmaCompiledEntry? entry = compiled.Rule is { } rule ? new(item.Rule, rule) : null;
                references.Add(new(metadata.Id, metadata.Name, entry));
                if (entry is not null) accepted.Add(entry);
                else rejected.Add(new(item.Rule, compiled.Error ?? "Unsupported rule."));
            }
            cursor = page.NextPath;
        } while (cursor is not null);
        SigmaRuleSet ruleSet = new(snapshot, accepted, rejected) { References = references };
        List<SigmaCorrelationEntry> correlations = new(correlationSources.Count);
        foreach ((SigmaSourceRule source, EventCountRule correlation) in correlationSources)
        {
            token.ThrowIfCancellationRequested();
            CorrelationPlanResult plan = CorrelationPlanner.Resolve(correlation, ruleSet);
            if (plan.Plan is { } ready) correlations.Add(new(source, ready));
            else rejected.Add(new(source, plan.Error ?? "Unsupported correlation."));
        }
        return ruleSet with { Correlations = correlations };
    }
}
