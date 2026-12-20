using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

using Vigiloom.Resources.Application;

namespace Vigiloom.Resources.Application.Publishing;

/// <summary>Owns the public/private settings of monitored resources.</summary>
public sealed class PublicationSettingsManager(IDbContextFactory<ResourcesDbContext> contexts, TimeProvider clock,
    ResourceWork outbox, ILogger<PublicationSettingsManager> logger)
{
    public async Task<PublicationSettings?> GetAsync(PublicationResourceKind kind, Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        if (kind == PublicationResourceKind.Device)
        {
            Device? row = await db.Devices.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, token);
            if (row is null) return null;
            return Settings(row.Id, row.IsPublic, row.PublicPolicyVersion, row.Version);
        }
        if (kind == PublicationResourceKind.Service)
        {
            ApplicationService? row = await db.ApplicationServices.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, token);
            return row is null ? null : Settings(row.Id, row.IsPublic, row.PublicPolicyVersion, row.Version,
                historyReady: row.IsPublic && row.PublicSince != DateTimeOffset.MaxValue);
        }
        if (kind == PublicationResourceKind.Group)
        {
            Group? row = await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id, token);
            return row is null ? null : Settings(row.Id, row.IsPublic, row.PublicPolicyVersion, row.Version);
        }
        return null;
    }

    public async Task<PublicationSaveResult> SetAsync(PublicationResourceKind kind, Guid id, PublicationChange change, Guid actor, CancellationToken token)
    {
        if (id.Version != 7 || actor == Guid.Empty || kind is < PublicationResourceKind.Device or > PublicationResourceKind.Group || !TryVersion(change.Version, out byte[] expected))
            return new(PublicationSaveStatus.Invalid);
        bool serviceHistory = kind == PublicationResourceKind.Service && change.PolicyVersion is PublicationPolicy.ServiceHistoryVersion or PublicationPolicy.ServiceHistoryDetailsVersion;
        if (kind != PublicationResourceKind.Device && change.Public && !serviceHistory && change.PolicyVersion != PublicationPolicy.BaselineVersion)
            return new(PublicationSaveStatus.Invalid);

        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
        bool previous = false;
        bool changedPolicy = false;
        Device? device = null;
        ApplicationService? service = null;
        if (kind == PublicationResourceKind.Device)
        {
            device = await db.Devices.SingleOrDefaultAsync(d => d.Id == id, token);
            if (device is null) return new(PublicationSaveStatus.NotFound);
            if (device.IsArchived) return new(PublicationSaveStatus.Conflict);
            DeviceEdit edit = ApplyDevice(device, change, actor, now);
            if (edit.Status != PublicationSaveStatus.Updated) return new(edit.Status);
            if (edit.Audit is null)
            {
                await transaction.CommitAsync(token);
                if (device.PublicSince == Device.PendingPublicSince) await DevicePublicationPeriod.ConfirmAsync(contexts, id, device.Version, logger, token);
                return new(PublicationSaveStatus.Updated, await GetAsync(kind, id, token));
            }
            previous = edit.Audit.PreviousPublic;
        }
        else if (kind == PublicationResourceKind.Service)
        {
            service = await db.ApplicationServices.SingleOrDefaultAsync(s => s.Id == id, token);
            if (service is null) return new(PublicationSaveStatus.NotFound);
            if (service.ArchivedAt is not null || !service.Version.AsSpan().SequenceEqual(expected)) return new(PublicationSaveStatus.Conflict);
            if (change.Public && !PublicationPolicy.TryValidateName(service.DisplayName, out _)) return new(PublicationSaveStatus.Invalid);
            previous = service.IsPublic;
            changedPolicy = previous && change.Public && service.PublicPolicyVersion != change.PolicyVersion;
            if (previous == change.Public && !changedPolicy)
            {
                await transaction.CommitAsync(token);
                if (service.PublicSince == DateTimeOffset.MaxValue) await ConfirmServiceAsync(id, service.Version, token);
                return new(PublicationSaveStatus.Updated, await GetAsync(kind, id, token));
            }
            service.SetPublication(change.Public, change.PolicyVersion, now);
        }
        else
        {
            Group? group = await db.Groups.SingleOrDefaultAsync(g => g.Id == id, token);
            if (group is null) return new(PublicationSaveStatus.NotFound);
            if (!group.Version.AsSpan().SequenceEqual(expected)) return new(PublicationSaveStatus.Conflict);
            if (change.Public && !PublicationPolicy.TryValidateName(group.Name, out _)) return new(PublicationSaveStatus.Invalid);
            previous = group.IsPublic;
            if (previous == change.Public && (!change.Public || group.PublicPolicyVersion == change.PolicyVersion))
            { await transaction.CommitAsync(token); return new(PublicationSaveStatus.Updated, await GetAsync(kind, id, token)); }
            group.SetPublication(change.Public, change.PolicyVersion, now);
        }
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateConcurrencyException) { return new(PublicationSaveStatus.Conflict); }

        await outbox.PublishAsync(db, new PublicationSettingAudit(actor, id, now, kind, previous, change.Public, false, false, changedPolicy), token);
        if (service is not null) await outbox.PublishAsync(db, new ApplicationPublicationChanged(id, service.Version), token);
        await db.Database.CurrentTransaction!.CommitAsync(token);
        if (device?.PublicSince == Device.PendingPublicSince) await DevicePublicationPeriod.ConfirmAsync(contexts, id, device.Version, logger, token);
        if (service?.PublicSince == DateTimeOffset.MaxValue) await ConfirmServiceAsync(id, service.Version, token);
        return new(PublicationSaveStatus.Updated, await GetAsync(kind, id, token));
    }

    internal sealed record DeviceEdit(PublicationSaveStatus Status, PublicationSettingAudit? Audit = null);

    internal static DeviceEdit ApplyDevice(Device device, PublicationChange change, Guid actor, DateTimeOffset now)
    {
        if (!TryVersion(change.Version, out byte[] expected) || !device.Version.AsSpan().SequenceEqual(expected))
            return new(PublicationSaveStatus.Conflict);
        if (change.Public && (change.PolicyVersion != PublicationPolicy.BaselineVersion || !PublicationPolicy.TryValidateName(device.Name, out _)))
            return new(PublicationSaveStatus.Invalid);
        bool previous = device.IsPublic;
        bool restart = previous && change.Public && device.PublicPolicyVersion != PublicationPolicy.BaselineVersion;
        if (previous == change.Public && !restart) return new(PublicationSaveStatus.Updated);
        device.SetPublication(change.Public, change.PolicyVersion, now, restart);
        return new(PublicationSaveStatus.Updated, new(actor, device.Id, now, PublicationResourceKind.Device, previous, change.Public, false, false, restart));
    }

    private async Task ConfirmServiceAsync(Guid id, byte[] version, CancellationToken token)
    {
        try
        {
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            ApplicationService? row = await db.ApplicationServices.SingleOrDefaultAsync(s => s.Id == id, token);
            if (row is null || row.ArchivedAt is not null || !row.IsPublic || row.PublicSince != DateTimeOffset.MaxValue || !row.Version.AsSpan().SequenceEqual(version)) return;
            DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
            row.ConfirmPublicSince(now);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateConcurrencyException) { }
        catch (Exception error) when (error is DbException or DbUpdateException && !token.IsCancellationRequested)
        { logger.LogWarning(error, "Unable to confirm the public history period for service {ServiceId}", id); }
    }

    private static PublicationSettings Settings(Guid id, bool isPublic, string? policy, byte[] version, bool? historyReady = null) =>
        new(id, isPublic, policy, Convert.ToBase64String(version), historyReady);

    private static bool TryVersion(string? value, out byte[] version)
    {
        version = [];
        try { version = Convert.FromBase64String(value ?? ""); return version.Length == 8; }
        catch (FormatException) { return false; }
    }
}
