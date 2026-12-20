using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Security.Application.Integrity;
using Vigiloom.Security.Domain;
using Vigiloom.Security.Domain.Integrity;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

internal static class ChangedFileScans
{
    // Integrity keys are ASCII. Leave room for the JSON-escaped rule body in the Agent's 512 KiB response.
    internal static IEnumerable<string[]> Batches(IReadOnlyList<IntegrityChange> changes)
    {
        List<string> keys = [];
        int bytes = 0;
        foreach (IntegrityChange change in changes)
        {
            if (change.After is not { Kind: IntegrityItemKind.File } item) continue;
            int size = JsonSerializer.SerializeToUtf8Bytes(item.Key).Length + 1;
            if (bytes + size > 96 * 1024)
            {
                yield return keys.ToArray();
                keys.Clear();
                bytes = 0;
            }
            bytes += size;
            keys.Add(item.Key);
        }
        if (keys.Count > 0) yield return keys.ToArray();
    }

    internal static async Task EnqueueAsync(SecurityAnalysisDbContext db, IntegrityScopeSetting setting, IntegrityScope scope,
        IntegrityOwner owner, IReadOnlyList<IntegrityChange> changes, DateTimeOffset now, IYaraScanNotifier? notifier, CancellationToken token)
    {
        if (setting.YaraRuleId is not Guid id || setting.YaraActor is not Guid actor ||
            scope is not { Enabled: true, Kind: IntegrityScopeKind.Directory }) return;
        YaraRuleSet? rule = null;
        foreach (string[] keys in Batches(changes))
        {
            rule ??= await db.YaraRules.AsNoTracking().SingleAsync(x => x.Id == id, token);
            db.YaraScans.Add(new YaraScan
            {
                Id = Guid.CreateVersion7(), AgentId = owner.AgentId, DeviceId = owner.DeviceId, RequestedBy = actor,
                FilePath = scope.Root, RuleName = rule.Name, Rules = rule.Rules, Directory = true,
                ChangedKeysJson = JsonSerializer.Serialize(keys), MaximumBytes = scope.MaximumFileBytes,
                TimeoutSeconds = 30, RequestedAt = now
            });
        }
        if (rule is null) return;
        await db.SaveChangesAsync(token);
        if (notifier is not null) await notifier.NotifyAsync(db, owner.AgentId, token);
    }
}
