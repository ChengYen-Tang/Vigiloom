using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Owns group state and membership transactions. Callers must authorize access.</summary>
public sealed class GroupManagement(IDbContextFactory<ResourcesDbContext> contexts, TimeProvider clock,
    IOperationAuditWriter<OperationAudit>? audit = null, GroupAuditOutbox? outbox = null) : IGroupManagement
{
    public const int PageSize = GroupLimits.PageSize;
    public const int MaxBatchSize = GroupLimits.MaxBatchSize;

    public async Task<GroupPage> ListAsync(string? search, int page, CancellationToken token)
    {
        page = Math.Clamp(page, 1, int.MaxValue / PageSize);
        search = search?.Trim();
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Group>? query = db.Groups.AsNoTracking();
        if (!string.IsNullOrEmpty(search)) query = query.Where(x => x.Name.Contains(search) || (x.Description != null && x.Description.Contains(search)));
        int total = await query.CountAsync(token);
        GroupRow[] rows = await Project(db, query.OrderBy(x => x.Name).ThenBy(x => x.RowId).Skip((page - 1) * PageSize).Take(PageSize)).ToArrayAsync(token);
        return new(rows.Select(Map).ToArray(), page, PageSize, total);
    }

    public async Task<GroupDetails?> GetAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        GroupRow? row = await Project(db, db.Groups.AsNoTracking().Where(x => x.Id == id)).SingleOrDefaultAsync(token);
        return row is null ? null : Map(row);
    }

    public async Task<DeviceGroupOption[]> GetDeviceGroupOptionsAsync(Guid? deviceId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Groups.OrderBy(group => group.Name).ThenBy(group => group.Id)
            .Select(group => new DeviceGroupOption(group.Id, group.Name,
                deviceId.HasValue && db.DeviceGroups.Any(link => link.DeviceId == deviceId && link.GroupId == group.Id)))
            .ToArrayAsync(token);
    }

    public async Task<DeviceGroupPage> ListForDeviceAsync(Guid deviceId, int page, CancellationToken token)
    {
        page = Math.Clamp(page, 1, int.MaxValue / PageSize);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Group> query = db.Groups.AsNoTracking().Where(g => db.DeviceGroups.Any(m => m.DeviceId == deviceId && m.GroupId == g.Id));
        int total = await query.CountAsync(token);
        page = Math.Min(page, total == 0 ? 1 : (total - 1) / PageSize + 1);
        DeviceGroupSummary[] items = await query.OrderBy(g => g.Name).ThenBy(g => g.RowId).Skip((page - 1) * PageSize).Take(PageSize)
            .Select(g => new DeviceGroupSummary(g.Id, g.Name)).ToArrayAsync(token);
        return new(items, page, PageSize, total);
    }

    /// <summary>Lists active devices; ungrouped means no memberships at all.</summary>
    public async Task<GroupDevicePage> ListDevicesAsync(Guid? groupId, bool ungrouped, bool? member, string? search, int page, CancellationToken token)
    {
        page = Math.Clamp(page, 1, int.MaxValue / PageSize);
        search = search?.Trim();
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Device>? devices = db.Devices.AsNoTracking().Where(x => !x.IsArchived);
        if (!string.IsNullOrEmpty(search)) devices = devices.Where(x => x.Name.Contains(search) || x.Address.Contains(search));
        if (ungrouped) devices = devices.Where(x => !db.DeviceGroups.Any(m => m.DeviceId == x.Id));
        if (groupId is not null && member is true) devices = devices.Where(x => db.DeviceGroups.Any(m => m.GroupId == groupId && m.DeviceId == x.Id));
        if (groupId is not null && member is false) devices = devices.Where(x => !db.DeviceGroups.Any(m => m.GroupId == groupId && m.DeviceId == x.Id));
        int total = await devices.CountAsync(token);
        GroupDevice[] items = await devices.OrderBy(x => x.Name).ThenBy(x => x.RowId).Skip((page - 1) * PageSize).Take(PageSize)
            .Select(x => new GroupDevice(x.Id, x.Name, x.Address, x.DeepMonitoring, x.IsEnabled,
                groupId != null && db.DeviceGroups.Any(m => m.GroupId == groupId && m.DeviceId == x.Id))).ToArrayAsync(token);
        return new(items, page, PageSize, total);
    }

    public async Task<GroupResult> CreateAsync(GroupInput input, Guid actor, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(actor, Guid.Empty);
        (string name, string? description, Dictionary<string, string[]> errors) = Validate(input, requireVersion: false);
        if (string.Equals(name, SelfServiceRegistration.GroupName, StringComparison.OrdinalIgnoreCase)) return ReservedName();
        if (errors.Count != 0) return new(GroupResultStatus.Invalid, Errors: errors);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
        Group group = new(name, description, now);
        db.Groups.Add(group);
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException ex) when (IsDuplicate(ex)) { return DuplicateName(); }
        await CommitAsync(db, transaction, new OperationAudit(actor, group.Id, now, new GroupChanged(GroupAction.Created, 0, 0)), token);
        return new(GroupResultStatus.Success, Map(new(group, 0, 0, 0, false)));
    }

    public async Task<GroupResult> UpdateAsync(Guid id, GroupInput input, Guid actor, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(actor, Guid.Empty);
        (string name, string? description, Dictionary<string, string[]> errors) = Validate(input, requireVersion: true);
        if (errors.Count != 0) return new(GroupResultStatus.Invalid, Errors: errors);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        var row = await db.Groups.Where(g => g.Id == id)
            .Select(g => new { Group = g, IsSelf = g.Name == SelfServiceRegistration.GroupName }).SingleOrDefaultAsync(token);
        if (row is null) return new(GroupResultStatus.NotFound);
        Group group = row.Group;
        if (row.IsSelf && name != group.Name ||
            !row.IsSelf && string.Equals(name, SelfServiceRegistration.GroupName, StringComparison.OrdinalIgnoreCase)) return ReservedName();
        if (row.IsSelf && input.IsPublic.HasValue) return new(GroupResultStatus.Protected);
        bool isPublic = input.IsPublic ?? group.IsPublic;
        bool publishedNameChanged = group.IsPublic && isPublic && name != group.Name;
        if (isPublic && (input.IsPublic.HasValue || publishedNameChanged) && !PublicationPolicy.TryValidateName(name, out _))
            return Invalid("public", "公開群組的名稱不能包含 IP 位址或控制字元。");
        PublicationChanged? publication = isPublic != group.IsPublic || publishedNameChanged
            ? new(PublicationResourceKind.Group, group.IsPublic, isPublic, publishedNameChanged) : null;
        db.Entry(group).Property(x => x.Version).OriginalValue = Convert.FromBase64String(input.Version!);
        DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
        group.Update(name, description, now);
        if (publication is not null) group.SetPublication(isPublic, isPublic ? PublicationPolicy.BaselineVersion : null, now);
        // A successful write must advance rowversion even if the timestamp has the same precision.
        db.Entry(group).Property(x => x.UpdatedAt).IsModified = true;
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateConcurrencyException) { return new(GroupResultStatus.Conflict); }
        catch (DbUpdateException ex) when (IsDuplicate(ex)) { return DuplicateName(); }
        await CommitAsync(db, transaction, new OperationAudit(actor, id, now, new GroupChanged(GroupAction.Updated, 0, 0)), token, publication);
        return new(GroupResultStatus.Success, await GetAsync(id, token));
    }

    public async Task<GroupResult> ChangeMembersAsync(Guid id, GroupMembershipChange change, Guid actor, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(actor, Guid.Empty);
        if (!TryVersion(change.Version, out byte[]? version)) return Invalid("version", "請重新整理後再試。");
        Guid[] add = change.Add ?? [];
        Guid[] remove = change.Remove ?? [];
        if (add.Length + remove.Length > MaxBatchSize || add.Any(x => x == Guid.Empty) || remove.Any(x => x == Guid.Empty) || add.Intersect(remove).Any())
            return Invalid("members", $"每次最多處理 {MaxBatchSize} 筆，且同一設備不能同時加入及移出。");
        Guid[] addIds = add.Distinct().ToArray();
        Guid[] removeIds = remove.Distinct().ToArray();
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        // Lock the group for membership/deletion and retain device locks until commit, without
        // serializable gap locks on unrelated groups' membership ranges.
        Group? group = await db.Groups.FromSqlInterpolated($"SELECT * FROM [resources].[Groups] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}").SingleOrDefaultAsync(token);
        if (group is null) return new(GroupResultStatus.NotFound);
        if (!group.Version.AsSpan().SequenceEqual(version)) return new(GroupResultStatus.Conflict);
        Guid[] found = await db.Devices.FromSqlRaw("SELECT * FROM [resources].[Devices] WITH (HOLDLOCK)")
            .Where(x => addIds.Contains(x.Id) && !x.IsArchived).Select(x => x.Id).ToArrayAsync(token);
        if (found.Length != addIds.Length) return Invalid("members", "設備不存在或已封存，請重新整理後再試。");
        List<DeviceGroup> relevant = await db.DeviceGroups.Where(x => x.GroupId == id && (addIds.Contains(x.DeviceId) || removeIds.Contains(x.DeviceId))).ToListAsync(token);
        HashSet<Guid>? present = relevant.Select(x => x.DeviceId).ToHashSet();
        db.DeviceGroups.AddRange(addIds.Where(x => !present.Contains(x)).Select(x => new DeviceGroup(id, x)));
        db.DeviceGroups.RemoveRange(relevant.Where(x => removeIds.Contains(x.DeviceId)));
        DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
        group.Touch(now);
        db.Entry(group).Property(x => x.UpdatedAt).IsModified = true;
        await db.SaveChangesAsync(token);
        await CommitAsync(db, transaction,
            new OperationAudit(actor, id, now, new GroupChanged(GroupAction.DevicesChanged, addIds.Count(x => !present.Contains(x)), relevant.Count(x => removeIds.Contains(x.DeviceId)))), token);
        return new(GroupResultStatus.Success, await GetAsync(id, token));
    }

    public async Task<GroupResult> DeleteAsync(Guid id, string? expectedVersion, Guid actor, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(actor, Guid.Empty);
        if (!TryVersion(expectedVersion, out byte[]? version)) return Invalid("version", "請重新整理後再試。");
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        Group? group = await db.Groups.FromSqlInterpolated($"SELECT * FROM [resources].[Groups] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}").SingleOrDefaultAsync(token);
        if (group is null) return new(GroupResultStatus.NotFound);
        if (!group.Version.AsSpan().SequenceEqual(version)) return new(GroupResultStatus.Conflict);
        if (await db.Groups.AnyAsync(g => g.Id == id && g.Name == SelfServiceRegistration.GroupName, token))
            return new(GroupResultStatus.Protected);
        await db.DeviceGroups.Where(x => x.GroupId == id).ExecuteDeleteAsync(token);
        await db.ServiceGroups.Where(x => x.GroupId == id).ExecuteDeleteAsync(token);
        db.Groups.Remove(group);
        await db.SaveChangesAsync(token);
        await CommitAsync(db, transaction, new OperationAudit(actor, id, clock.GetUtcNow().ToUniversalTime(), new GroupChanged(GroupAction.Deleted, 0, 0)), token);
        return new(GroupResultStatus.Success);
    }

    private async Task CommitAsync(ResourcesDbContext db, IDbContextTransaction transaction, OperationAudit record, CancellationToken token,
        PublicationChanged? publication = null)
    {
        if (outbox is not null) await outbox.CommitAsync(db, record, token, publication);
        else
        {
            if (audit is null) throw new InvalidOperationException("A group audit writer is required.");
            await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), record, token);
            if (publication is not null)
                await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
                    new OperationAudit(record.ActorId, record.ResourceId, record.OccurredAt, publication), token);
            await transaction.CommitAsync(token);
        }
    }

    private static IQueryable<GroupRow> Project(ResourcesDbContext db, IQueryable<Group> query) => query.Select(g => new GroupRow(g,
        db.DeviceGroups.Count(m => m.GroupId == g.Id && db.Devices.Any(d => d.Id == m.DeviceId && !d.IsArchived)),
        db.DeviceGroups.Count(m => m.GroupId == g.Id && db.Devices.Any(d => d.Id == m.DeviceId && d.IsArchived)),
        db.ServiceGroups.Count(m => m.GroupId == g.Id), g.Name == SelfServiceRegistration.GroupName));
    private static GroupDetails Map(GroupRow x) => new(x.Group.Id, x.Group.Name, x.Group.Description, x.ActiveCount, x.ArchivedCount,
        x.ServiceCount, x.Group.CreatedAt, x.Group.UpdatedAt, Convert.ToBase64String(x.Group.Version), x.IsSelf) { IsPublic = x.Group.IsPublic };
    private sealed record GroupRow(Group Group, int ActiveCount, int ArchivedCount, int ServiceCount, bool IsSelf);

    private static (string Name, string? Description, Dictionary<string, string[]> Errors) Validate(GroupInput input, bool requireVersion)
    {
        string name = input.Name?.Trim() ?? "";
        string? description = input.Description?.Trim();
        if (description?.Length == 0) description = null;
        Dictionary<string, string[]>? errors = new();
        if (name.Length is 0 or > 256) errors["name"] = ["請輸入 1 至 256 個字元的群組名稱。"];
        if (description?.Length > 1024) errors["description"] = ["說明最多 1024 個字元。"];
        if (requireVersion && !TryVersion(input.Version, out _)) errors["version"] = ["請重新整理後再試。"];
        return (name, description, errors);
    }

    private static bool TryVersion(string? text, out byte[] version)
    {
        version = [];
        if (string.IsNullOrEmpty(text)) return false;
        try { version = Convert.FromBase64String(text); return version.Length == 8; }
        catch (FormatException) { return false; }
    }

    private static bool IsDuplicate(DbUpdateException exception) => exception.InnerException is SqlException { Number: 2601 or 2627 };
    private static GroupResult ReservedName() => Invalid("name", "Self 是系統保留的群組名稱。");
    private static GroupResult DuplicateName() => Invalid("name", "已有相同名稱的群組，請使用其他名稱。");
    private static GroupResult Invalid(string field, string message) => new(GroupResultStatus.Invalid, Errors: new Dictionary<string, string[]> { [field] = [message] });
}
