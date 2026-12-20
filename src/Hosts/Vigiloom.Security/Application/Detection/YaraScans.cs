using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Security.Domain;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

/// <summary>Manages security-owned YARA work for an Agent verified by Resources.</summary>
public sealed class YaraScans(IDbContextFactory<SecurityAnalysisDbContext> contexts, TimeProvider clock, IYaraScanNotifier? notifier = null, IYaraTimelineWriter? timeline = null)
{
    public async Task<YaraScanJob?> QuickAsync(YaraQuickScan command, YaraLibrary library, CancellationToken token)
    {
        YaraRule? rule = await library.GetAsync(command.RuleId, token);
        if (rule?.Rules is null) return null;
        return await CreateAsync(command.Identity, new(command.Path, rule.Rules, 64 * 1024 * 1024, 30, command.Directory, RuleName: rule.Name), command.Actor, token);
    }

    public async Task<YaraScanJob?> CreateAsync(RegisteredAgentIdentity identity, YaraScanRequest request, Guid actor, CancellationToken token)
    {
        if (identity is null || identity.AgentId.Version != 7 || identity.DeviceId.Version != 7 || identity.DeviceGeneration < 0 || actor.Version != 7 || !Valid(request))
            throw new ArgumentException("Invalid scan request.");
        YaraScan scan = new()
        { Id = Guid.CreateVersion7(), AgentId = identity.AgentId, DeviceId = identity.DeviceId,
            RequestedBy = actor, Directory = request.Directory, RuleName = request.RuleName, FilePath = request.FilePath, Rules = request.Rules, MaximumBytes = request.MaximumBytes,
            TimeoutSeconds = request.TimeoutSeconds, RequestedAt = clock.GetUtcNow() };
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        if (await DeviceHistoryDeletion.IsDeletedAsync(db, identity.DeviceId, token)) return null;
        db.YaraScans.Add(scan);
        await db.SaveChangesAsync(token);
        if (notifier is not null) await notifier.NotifyAsync(db, scan.AgentId, token);
        await transaction.CommitAsync(token);
        return View(scan);
    }

    public async Task<IReadOnlyList<YaraScanJob>> ListAsync(Guid deviceId, CancellationToken token)
    {
        if (deviceId.Version != 7) throw new ArgumentException("Invalid device.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        YaraScan[] rows = await db.YaraScans.AsNoTracking().Where(x => x.DeviceId == deviceId)
            .OrderByDescending(x => x.RequestedAt).ThenByDescending(x => x.RowId).Take(100).ToArrayAsync(token);
        return rows.Select(View).ToArray();
    }

    public async Task<YaraScanJob?> NextAsync(RegisteredAgentIdentity identity, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        YaraScan? row = await db.YaraScans.AsNoTracking().Where(x => x.AgentId == identity.AgentId && x.DeviceId == identity.DeviceId && x.Outcome == null)
            .OrderBy(x => x.RequestedAt).ThenBy(x => x.RowId).FirstOrDefaultAsync(token);
        return row is null ? null : View(row);
    }

    public async Task<YaraScanJob?> GetAsync(Guid deviceId, Guid scanId, CancellationToken token)
    {
        if (deviceId.Version != 7 || scanId.Version != 7) throw new ArgumentException("Invalid scan.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        YaraScan? row = await db.YaraScans.AsNoTracking().SingleOrDefaultAsync(x => x.DeviceId == deviceId && x.Id == scanId, token);
        return row is null ? null : View(row);
    }

    public async Task<bool> CancelAsync(Guid deviceId, Guid scanId, CancellationToken token)
    {
        if (deviceId.Version != 7 || scanId.Version != 7) throw new ArgumentException("Invalid scan.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = clock.GetUtcNow();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        YaraScan? scan = await db.YaraScans.Where(x => x.Id == scanId && x.DeviceId == deviceId && x.Outcome == null)
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (scan is null) return false;
        bool changed = await db.YaraScans.Where(x => x.Id == scanId && x.DeviceId == deviceId && x.Outcome == null)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Outcome, (int)YaraScanOutcome.Cancelled)
                .SetProperty(x => x.CompletedAt, now).SetProperty(x => x.Output, "").SetProperty(x => x.Error, "")
                .SetProperty(x => x.OutputTruncated, false), token) == 1;
        if (changed && notifier is not null) await notifier.NotifyAsync(db, scan.AgentId, token);
        if (changed && timeline is not null) await timeline.RecordAsync(db, scanId, deviceId, scan.FilePath, (int)YaraScanOutcome.Cancelled, now, token);
        await transaction.CommitAsync(token);
        return changed;
    }

    private static bool Valid(YaraScanRequest? request) => request is not null &&
        !string.IsNullOrWhiteSpace(request.FilePath) && request.FilePath.Length <= 1024 &&
        !request.FilePath.Any(char.IsControl) && request.ChangedKeys is null && request.RuleName is not { Length: > 120 } &&
        YaraLibrary.ValidRules(request.Rules) &&
        request.MaximumBytes is > 0 and <= 1073741824 && request.TimeoutSeconds is >= 1 and <= 3600;

    private static YaraScanJob View(YaraScan scan) => new(scan.Id, scan.AgentId, scan.DeviceId, scan.RequestedBy,
        new(scan.FilePath, scan.Rules, scan.MaximumBytes, scan.TimeoutSeconds, scan.Directory,
            scan.ChangedKeysJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<string[]>(scan.ChangedKeysJson), scan.RuleName), scan.RequestedAt,
        scan.Outcome is { } result ? new((YaraScanOutcome)result, scan.Output ?? "", scan.Error ?? "", scan.OutputTruncated ?? false, scan.CompletedAt!.Value, scan.EngineVersion) : null,
        scan.StartedAt);
}
