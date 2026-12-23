using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Operations;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Manages group membership against the resource-owned application catalogue.</summary>
public sealed class ServiceGroupManagement(IDbContextFactory<ResourcesDbContext> contexts, GroupManagement groups, TimeProvider clock, GroupAuditOutbox audit)
{
    public async Task<ServiceGroupLinkPage> ListGroupsAsync(Guid serviceId, int page, CancellationToken token)
    {
        const int pageSize = 20;
        page = Math.Clamp(page, 1, 1000);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        ServiceGroupLink[] rows = await (from membership in db.ServiceGroups.AsNoTracking()
                          join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                          where membership.ServiceId == serviceId
                          orderby g.Name, g.RowId
                          select new ServiceGroupLink(g.Id, g.Name))
            .Skip((page - 1) * pageSize).Take(pageSize + 1).ToArrayAsync(token);
        return new(rows.Take(pageSize).ToArray(), page < 1000 && rows.Length > pageSize);
    }

    public async Task<GroupServicePage> ListAsync(Guid? groupId, bool ungrouped, bool? member, string? search, int page, CancellationToken token, bool excludeSelf = false, bool archived = false)
    {
        const int pageSize = GroupLimits.PageSize;
        page = Math.Clamp(page, 1, int.MaxValue / pageSize);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<ApplicationService> query = Filter(db, groupId, ungrouped, member, search, excludeSelf, archived);
        int total = await query.CountAsync(token);
        GroupService[] items = await PageRows(db, query, groupId, (page - 1) * pageSize, pageSize).ToArrayAsync(token);
        return new(items, page, pageSize, total);
    }

    public async Task<GroupServiceOverviewPage> ListForOverviewAsync(Guid? groupId, bool ungrouped, bool? member,
        string? search, bool excludeSelf, int page, CancellationToken token)
    {
        const int pageSize = GroupServiceOverviewPage.MaximumPageSize;
        const int defaultPageSize = GroupLimits.PageSize;
        page = Math.Clamp(page, 1, int.MaxValue / defaultPageSize);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<ApplicationService> query = Filter(db, groupId, ungrouped, member, search, excludeSelf);
        // The page starts on the legacy 50-row boundary even when returning 250 rows.
        GroupService[] rows = await PageRows(db, query, groupId, (page - 1) * defaultPageSize, pageSize + 1).ToArrayAsync(token);
        return new(rows.Length > pageSize ? rows[..pageSize] : rows, page, pageSize, HasMore: rows.Length > pageSize);
    }

    private static IQueryable<GroupService> PageRows(ResourcesDbContext db, IQueryable<ApplicationService> query, Guid? groupId, int skip, int take) =>
        query.OrderBy(s => s.DisplayName).ThenBy(s => s.RowId).Skip(skip).Take(take)
            .Select(s => new GroupService(s.Id, s.DisplayName, s.Environment,
                groupId != null && db.ServiceGroups.Any(m => m.GroupId == groupId && m.ServiceId == s.Id)));

    internal static IQueryable<ApplicationService> Filter(ResourcesDbContext db, Guid? groupId, bool ungrouped, bool? member,
        string? search, bool excludeSelf, bool archived = false)
    {
        search = search?.Trim();
        IQueryable<ApplicationService> query = db.ApplicationServices.AsNoTracking().Where(s => (s.ArchivedAt != null) == archived);
        if (!string.IsNullOrEmpty(search)) query = query.Where(s => s.DisplayName.Contains(search) || s.Environment.Contains(search));
        if (ungrouped) query = query.Where(s => !db.ServiceGroups.Any(m => m.ServiceId == s.Id));
        if (excludeSelf && groupId is null)
            query = query.Where(s => !db.ServiceGroups.Any(m => m.ServiceId == s.Id &&
                db.Groups.Any(g => g.Id == m.GroupId && g.Name == SelfServiceRegistration.GroupName)));
        if (groupId is not null && member is true) query = query.Where(s => db.ServiceGroups.Any(m => m.GroupId == groupId && m.ServiceId == s.Id));
        if (groupId is not null && member is false) query = query.Where(s => !db.ServiceGroups.Any(m => m.GroupId == groupId && m.ServiceId == s.Id));
        return query;
    }

    public async Task<GroupResult> ChangeAsync(Guid id, GroupMembershipChange change, Guid actor, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(actor, Guid.Empty);
        byte[] version;
        try { version = Convert.FromBase64String(change.Version ?? ""); }
        catch (FormatException) { return Invalid("version", "請重新整理後再試。"); }
        if (version.Length != 8) return Invalid("version", "請重新整理後再試。");
        Guid[] add = change.Add ?? [];
        Guid[] remove = change.Remove ?? [];
        if (add.Length + remove.Length > GroupManagement.MaxBatchSize || add.Any(x => x == Guid.Empty) ||
            remove.Any(x => x == Guid.Empty) || add.Intersect(remove).Any())
            return Invalid("members", "選取的服務無效或超過數量上限。");
        Guid[] addIds = add.Distinct().ToArray();
        Guid[] removeIds = remove.Distinct().ToArray();
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Group? group = await db.Groups.FromSql($"SELECT * FROM [resources].[Groups] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}").SingleOrDefaultAsync(token);
        if (group is null) return new(GroupResultStatus.NotFound);
        if (!group.Version.AsSpan().SequenceEqual(version)) return new(GroupResultStatus.Conflict);
        // Keep a concurrent deletion from removing memberships before this insert commits.
        int count = await db.ApplicationServices.FromSqlRaw("SELECT * FROM [resources].[ApplicationServices] WITH (UPDLOCK)")
            .Where(s => s.ArchivedAt == null && addIds.Contains(s.Id)).CountAsync(token);
        if (count != addIds.Length) return Invalid("members", "服務不存在，請重新整理後再試。");
        List<ServiceGroup> existing = await db.ServiceGroups.Where(m => m.GroupId == id && (addIds.Contains(m.ServiceId) || removeIds.Contains(m.ServiceId))).ToListAsync(token);
        HashSet<Guid>? present = existing.Select(m => m.ServiceId).ToHashSet();
        db.ServiceGroups.AddRange(addIds.Where(serviceId => !present.Contains(serviceId)).Select(serviceId => new ServiceGroup(id, serviceId)));
        db.ServiceGroups.RemoveRange(existing.Where(m => removeIds.Contains(m.ServiceId)));
        DateTimeOffset now = clock.GetUtcNow().ToUniversalTime();
        group.Touch(now);
        db.Entry(group).Property(g => g.UpdatedAt).IsModified = true;
        await db.SaveChangesAsync(token);
        await audit.CommitAsync(db, new OperationAudit(actor, id, now, new GroupChanged(GroupAction.ServicesChanged,
            addIds.Count(x => !present.Contains(x)), existing.Count(x => removeIds.Contains(x.ServiceId)))), token);
        return new(GroupResultStatus.Success, await groups.GetAsync(id, token));
    }

    private static GroupResult Invalid(string field, string message) =>
        new(GroupResultStatus.Invalid, Errors: new Dictionary<string, string[]> { [field] = [message] });
}
