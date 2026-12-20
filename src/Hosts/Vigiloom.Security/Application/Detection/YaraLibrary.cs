using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Security.Application.Integrity;
using Vigiloom.Security.Domain;
using Vigiloom.Security.Domain.Integrity;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

public sealed class YaraLibrary(IDbContextFactory<SecurityAnalysisDbContext> contexts)
{
    public async Task<YaraRule[]> ListAsync(CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.YaraRules.AsNoTracking().OrderBy(x => x.Name)
            .Select(x => new YaraRule(x.Id, x.Name, x.Source, Convert.ToBase64String(x.Version), null)).ToArrayAsync(token);
    }

    public async Task<YaraRule?> GetAsync(Guid id, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        YaraRuleSet? rule = await db.YaraRules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
        return rule is null ? null : new(rule.Id, rule.Name, rule.Source, Convert.ToBase64String(rule.Version), rule.Rules);
    }

    public async Task<bool> SaveAsync(YaraRuleInput input, CancellationToken token)
    {
        if (input.Actor.Version != 7 || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 120 ||
            input.Source is { Length: > 1024 } || !ValidRules(input.Rules)) throw new ArgumentException("Invalid rule set.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        YaraRuleSet? rule;
        if (input.Id is Guid id)
        {
            rule = await db.YaraRules.SingleOrDefaultAsync(x => x.Id == id, token);
            if (rule is null || Convert.ToBase64String(rule.Version) != input.Version) return false;
        }
        else
        {
            rule = new() { Name = input.Name, Rules = input.Rules };
            db.YaraRules.Add(rule);
        }
        rule.Name = input.Name.Trim();
        rule.Rules = input.Rules;
        rule.Source = string.IsNullOrWhiteSpace(input.Source) ? null : input.Source.Trim();
        rule.UpdatedBy = input.Actor;
        return await CommitAsync(db, token);
    }

    // Include directives would read additional files from the Agent, outside the reviewed rule set.
    public static bool ValidRules(string? rules) => !string.IsNullOrWhiteSpace(rules) && rules.Length <= 65536 &&
        !rules.Contains('\0') && !System.Text.RegularExpressions.Regex.IsMatch(rules, @"\binclude\b(?=\s*[""/])",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public async Task<bool> DeleteAsync(Guid id, string version, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        YaraRuleSet? rule = await db.YaraRules.SingleOrDefaultAsync(x => x.Id == id, token);
        if (rule is null || Convert.ToBase64String(rule.Version) != version) return false;
        db.YaraRules.Remove(rule);
        return await CommitAsync(db, token);
    }

    public async Task<YaraScope[]> ScopesAsync(Guid device, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IntegrityScopeSetting[] scopes = await db.IntegrityScopes.AsNoTracking().Where(x => x.DeviceId == device && x.RetiredAt == null)
            .OrderBy(x => x.RowId).ToArrayAsync(token);
        return scopes.Select(x => (Setting: x, Policy: IntegrityConfiguration.View(x)))
            .Where(x => x.Policy.Scope is { Kind: IntegrityScopeKind.Directory, Enabled: true })
            .Select(x => new YaraScope(x.Setting.Id, x.Policy.Scope.Root, x.Setting.YaraRuleId, x.Policy.Version)).ToArray();
    }

    public async Task<bool> AssignScopeAsync(Guid device, YaraBinding input, CancellationToken token)
    {
        if (input.Actor.Version != 7) throw new ArgumentException("Invalid administrator.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IntegrityScopeSetting? scope = await db.IntegrityScopes.SingleOrDefaultAsync(x =>
            x.Id == input.ScopeId && x.DeviceId == device && x.RetiredAt == null, token);
        if (scope is null || Convert.ToBase64String(scope.Version) != input.Version ||
            IntegrityConfiguration.View(scope).Scope is not { Kind: IntegrityScopeKind.Directory, Enabled: true }) return false;
        scope.YaraRuleId = input.RuleId;
        scope.YaraActor = input.RuleId.HasValue ? input.Actor : null;
        return await CommitAsync(db, token);
    }

    private static async Task<bool> CommitAsync(SecurityAnalysisDbContext db, CancellationToken token)
    {
        try { await db.SaveChangesAsync(token); return true; }
        catch (DbUpdateConcurrencyException) { return false; }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 547 or 2601 or 2627 }) { return false; }
    }
}
