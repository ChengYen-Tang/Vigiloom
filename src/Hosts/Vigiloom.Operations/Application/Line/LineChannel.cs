using System.Data;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Line;

public sealed record LineGroupView(Guid Id, string ExternalId, string? Name, bool Approved, DateTimeOffset LastSeenAt);
public sealed record LineChannelView(bool Enabled, bool HasAccessToken, bool HasChannelSecret, IReadOnlyList<LineGroupView> Groups, int AggregationSeconds = 10);
public sealed record LineChannelUpdate([property: JsonRequired] bool Enabled, string? AccessToken, string? ChannelSecret, int? AggregationSeconds = null);

/// <summary>Stores channel credentials and groups; webhook discovery never approves a group.</summary>
public sealed class LineChannel(IDbContextFactory<OperationsDbContext> contexts, IDataProtectionProvider protection, TimeProvider clock,
    IOperationAuditWriter<OperationAudit> audit)
{
    internal const string ProtectionPurpose = "Vigiloom.Line.Channel.v1";
    private readonly IDataProtector protector = protection.CreateProtector(ProtectionPurpose);

    public async Task<LineChannelView> GetAsync(CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        LineSettings? settings = await db.LineSettings.AsNoTracking().SingleOrDefaultAsync(token);
        LineGroupView[] groups = await db.LineGroups.AsNoTracking().OrderByDescending(x => x.LastSeenAt)
            .Select(x => new LineGroupView(x.Id, x.ExternalId, x.Name, x.Approved, x.LastSeenAt)).ToArrayAsync(token);
        return new(settings?.Enabled ?? false, settings?.ProtectedAccessToken is not null,
            settings?.ProtectedChannelSecret is not null, groups, settings?.AggregationSeconds ?? 10);
    }

    public async Task<bool> SaveAsync(LineChannelUpdate update, Guid actor, CancellationToken token)
    {
        if (actor == Guid.Empty || update.AccessToken is { Length: > 4096 } || update.ChannelSecret is { Length: > 4096 } ||
            update.AggregationSeconds is < 0 or > 300) return false;
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        LineSettings? settings = await db.LineSettings.SingleOrDefaultAsync(token);
        if (settings is null) { settings = new LineSettings(); db.LineSettings.Add(settings); }
        if (!string.IsNullOrWhiteSpace(update.AccessToken)) settings.ProtectedAccessToken = protector.Protect(update.AccessToken.Trim());
        if (!string.IsNullOrWhiteSpace(update.ChannelSecret)) settings.ProtectedChannelSecret = protector.Protect(update.ChannelSecret.Trim());
        if (update.Enabled && (settings.ProtectedAccessToken is null || settings.ProtectedChannelSecret is null)) return false;
        if (update.Enabled && !settings.Enabled)
            settings.LastNotificationRowId = await db.Notifications.MaxAsync(x => (long?)x.RowId, token) ?? 0;
        settings.Enabled = update.Enabled;
        if (update.AggregationSeconds is { } seconds) settings.AggregationSeconds = seconds;
        if (!settings.Enabled) settings.AggregationStartedAt = null;
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actor, settings.Id, clock.GetUtcNow(), new LineSettingsChanged(LineAuditAction.Channel, update.Enabled,
                !string.IsNullOrWhiteSpace(update.AccessToken), !string.IsNullOrWhiteSpace(update.ChannelSecret))), token);
        await transaction.CommitAsync(token);
        return true;
    }

    public async Task<bool> SetGroupAsync(Guid id, string? name, bool approved, Guid actor, CancellationToken token)
    {
        if (actor == Guid.Empty || name is { Length: > 256 }) return false;
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        LineGroup? group = await db.LineGroups.SingleOrDefaultAsync(x => x.Id == id, token);
        if (group is null) return false;
        group.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        group.Approved = approved;
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actor, group.Id, clock.GetUtcNow(), new LineSettingsChanged(LineAuditAction.Group, approved, false, false)), token);
        await transaction.CommitAsync(token);
        return true;
    }

    public async Task<string?> GetChannelSecretAsync(CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        string? secret = await db.LineSettings.AsNoTracking().Select(x => x.ProtectedChannelSecret).SingleOrDefaultAsync(token);
        return secret is null ? null : protector.Unprotect(secret);
    }

    public async Task RecordCandidatesAsync(IReadOnlyList<string> candidates, CancellationToken token)
    {
        if (candidates.Count == 0) return;
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        Dictionary<string, LineGroup> existing = await db.LineGroups.Where(x => candidates.Contains(x.ExternalId)).ToDictionaryAsync(x => x.ExternalId, token);
        DateTimeOffset now = clock.GetUtcNow();
        foreach (string? externalId in candidates)
        {
            if (existing.TryGetValue(externalId, out LineGroup? group)) group.LastSeenAt = now;
            else db.LineGroups.Add(new LineGroup { ExternalId = externalId, LastSeenAt = now });
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }
}
