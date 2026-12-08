using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Security.Application.Detection.Correlation;
using Vigiloom.Security.Application.Intelligence.Sigma;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

/// <summary>Lists a bounded page of attributed rules and their local test and activation state.</summary>
public sealed class SigmaRuleInventory(IDbContextFactory<SecurityAnalysisDbContext> contexts, ISigmaCatalog catalog)
{
    public static bool ValidCursor(string? cursor) => SigmaRuleValidation.ValidCursor(cursor);

    public async Task<SigmaDetectionRulePage> GetAsync(string? cursor, CancellationToken token)
    {
        if (cursor is not null && !SigmaRuleValidation.TryReadCursor(cursor, out _)) throw new ArgumentException("Invalid rule cursor.", nameof(cursor));
        SigmaRuleCursor? position = null;
        if (cursor is not null) SigmaRuleValidation.TryReadCursor(cursor, out position);
        SigmaSnapshot? snapshot = await catalog.GetActiveAsync(token);
        if (snapshot.Availability != SigmaAvailability.Ready) return new(snapshot, [], null);
        if (position is not null && (position.SourceId != snapshot.SourceId || position.RevisionId != snapshot.RevisionId ||
            position.ActivationVersion != snapshot.ActivationVersion))
            return new(snapshot with { Availability = SigmaAvailability.SelectionChanged }, [], null);
        SigmaSourceContentPage page = await catalog.ReadContentPageAsync(snapshot, position?.AfterPath, token);
        if (page.Availability != SigmaAvailability.Ready) return new(snapshot with { Availability = page.Availability }, [], null);
        if (page.Rules.Any(x => x.Rule is null || x.Content is null || x.Availability != SigmaAvailability.Ready))
            return new(snapshot with { Availability = SigmaAvailability.Unavailable }, [], null);
        SigmaRuleSet? correlations = null;
        if (page.Rules.Any(x => SigmaRuleValidator.Validate(x.Content!).IsCorrelation))
        {
            correlations = await new SigmaRuleSetLoader(catalog).LoadAsync(token);
            if (correlations.Snapshot != snapshot) return new(correlations.Snapshot, [], null);
        }
        string[] paths = page.Rules.Select(x => x.Rule!.Path).ToArray();
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        Guid sourceId = snapshot.SourceId!.Value;
        Guid revisionId = snapshot.RevisionId!.Value;
        var settings = await (from setting in db.SigmaRuleActivations.AsNoTracking()
            join test in db.SigmaRuleTests.AsNoTracking() on setting.TestId equals test.Id
            where setting.SourceId == sourceId && paths.Contains(setting.Path)
            select new { setting.Path, setting.Enabled, setting.Version, setting.TestId, TestPath = test.Path, test.SourceId, test.RevisionId,
                test.ActivationVersion, test.MatcherVersion, test.Digest, test.Passed, test.SamplesJson }).ToDictionaryAsync(x => x.Path, StringComparer.Ordinal, token);
        var latest = await db.SigmaRuleTests.AsNoTracking()
            .Where(x => x.SourceId == sourceId && x.RevisionId == revisionId && x.ActivationVersion == snapshot.ActivationVersion &&
                x.MatcherVersion == SigmaTesting.MatcherVersion && paths.Contains(x.Path))
            .GroupBy(x => x.Path).Select(g => g.OrderByDescending(x => x.TestedAt).ThenByDescending(x => x.RowId)
                .Select(x => new { x.Path, x.Id, x.Passed, x.Digest, x.SamplesJson }).First()).ToDictionaryAsync(x => x.Path, StringComparer.Ordinal, token);
        List<SigmaDetectionRuleItem> items = new(page.Rules.Count);
        foreach (SigmaSourceContent? item in page.Rules)
        {
            if (item.Rule is null || item.Content is null) return new(snapshot with { Availability = SigmaAvailability.Unavailable }, [], null);
            SigmaSourceRule rule = item.Rule;
            SigmaRuleMetadata metadata = SigmaRuleValidator.Validate(item.Content);
            SigmaCompileResult? compiled = metadata.IsCorrelation ? null : SigmaRuleCompiler.Compile(item.Content, metadata);
            SigmaCorrelationEntry? correlation = metadata.IsCorrelation ? correlations!.Correlations.SingleOrDefault(x => x.Source.Path == rule.Path) : null;
            bool supported = compiled?.Rule is not null || correlation is not null;
            string? reason = metadata.IsCorrelation ? correlations!.Rejected.FirstOrDefault(x => x.Source.Path == rule.Path)?.Reason : compiled?.Error;
            settings.TryGetValue(rule.Path, out var setting);
            latest.TryGetValue(rule.Path, out var test);
            if (test is not null && test.Digest != rule.Sha256) test = null;
            bool current = setting is { Enabled: true, Passed: true } && supported &&
                setting.SourceId == sourceId && setting.RevisionId == revisionId && setting.ActivationVersion == snapshot.ActivationVersion &&
                setting.MatcherVersion == SigmaTesting.MatcherVersion && setting.TestPath == rule.Path && setting.Digest == rule.Sha256 &&
                SigmaExceptions.TryRead(setting.SamplesJson, out _) &&
                (correlation is null || CorrelationTestEvidence.Matches(setting.SamplesJson, correlation));
            IReadOnlyList<SigmaRuleException> latestExceptions = [];
            if (test is not null && !SigmaExceptions.TryRead(test.SamplesJson, out latestExceptions)) test = null;
            IReadOnlyList<SigmaRuleException> activeExceptions = [];
            if (setting is not null) SigmaExceptions.TryRead(setting.SamplesJson, out activeExceptions);
            items.Add(new(rule, supported, reason, test?.Id, test?.Passed,
                setting?.Enabled ?? false, current, setting is null ? "" : Convert.ToBase64String(setting.Version), latestExceptions, setting?.TestId, activeExceptions));
        }
        if (await catalog.GetActiveAsync(token) != snapshot) return new(snapshot with { Availability = SigmaAvailability.SelectionChanged }, [], null);
        string? next = page.NextPath is null ? null : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new SigmaRuleCursor(sourceId, revisionId, snapshot.ActivationVersion!, page.NextPath)));
        return new(snapshot, items, next);
    }

    public async Task<SigmaRuleStatePage> GetStatesAsync(int page, CancellationToken token)
    {
        if (page is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(page));
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        var rows = await db.SigmaRuleActivations.AsNoTracking().OrderBy(x => x.RowId).Skip((page - 1) * 50).Take(51)
            .Select(x => new { x.SourceId, x.Path, x.TestId, x.Enabled, x.Version }).ToArrayAsync(token);
        return new(rows.Take(50).Select(x => new SigmaRuleStateItem(x.SourceId, x.Path, x.TestId, x.Enabled,
            Convert.ToBase64String(x.Version))).ToArray(), page, rows.Length > 50 && page < 1000);
    }

}
