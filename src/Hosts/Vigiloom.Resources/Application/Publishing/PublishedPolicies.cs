using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application.Publishing;

/// <summary>Reads current public authorization directly from the owning database.</summary>
public sealed class PublishedPolicies(IDbContextFactory<ResourcesDbContext> contexts)
{
    private const int PageSize = 50;

    private static IQueryable<Group> PublicGroups(ResourcesDbContext db) =>
        db.Groups.AsNoTracking().Where(g => g.IsPublic &&
            EF.Functions.Collate(g.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.BaselineVersion + "!");

    // Filter before paging. The same gate applies to direct lookups and history rechecks.
    private static IQueryable<Device> PublicDevices(ResourcesDbContext db, Guid? groupId)
    {
        IQueryable<Group> groups = PublicGroups(db);
        if (groupId is Guid selected) groups = groups.Where(g => g.Id == selected);
        return db.Devices.AsNoTracking().Where(d => d.IsPublic && !d.IsArchived &&
            db.DeviceGroups.Any(m => m.DeviceId == d.Id && groups.Any(g => g.Id == m.GroupId)));
    }

    private sealed record DeviceRow(Device Device, PublicTemplate? Template);

    public async Task<PublicPage<PublishedGroupSummary>> GroupsAsync(string? search, int page, CancellationToken token)
    {
        ValidatePage(page);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Group> groups = PublicGroups(db);
        if (!string.IsNullOrWhiteSpace(search)) groups = groups.Where(g => g.Name.Contains(search));
        IQueryable<GroupSummaryRow> query = GroupSummaries(db, groups);
        GroupSummaryRow[] rows = await query.OrderBy(x => x.Group.Name).ThenBy(x => x.Group.RowId)
            .Skip((page - 1) * PageSize).Take(PageSize + 1).ToArrayAsync(token);
        PublishedGroupSummary[] items = rows.Select(MapGroup).OfType<PublishedGroupSummary>().Take(PageSize).ToArray();
        return new(items, page, rows.Length > PageSize);
    }

    public async Task<PublishedGroupSummary?> GroupSummaryAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Group> groups = PublicGroups(db).Where(g => g.Id == id);
        GroupSummaryRow? row = await GroupSummaries(db, groups).SingleOrDefaultAsync(token);
        return row is null ? null : MapGroup(row);
    }

    private static IQueryable<GroupSummaryRow> GroupSummaries(ResourcesDbContext db, IQueryable<Group> groups) => groups.Select(g => new GroupSummaryRow
        {
            Group = g,
            DeviceCount = db.DeviceGroups.Count(m => m.GroupId == g.Id && db.Devices.Any(d => d.Id == m.DeviceId && d.IsPublic && !d.IsArchived &&
                ((d.PublicTemplateId == null && EF.Functions.Collate(d.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.BaselineVersion + "!") ||
                (EF.Functions.Collate(d.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.TemplateVersion + "!" && db.PublicTemplates.Any(t => t.Id == d.PublicTemplateId && !t.IsRetired))))),
            ServiceCount = db.ServiceGroups.Count(m => m.GroupId == g.Id && db.ApplicationServices.Any(s => s.Id == m.ServiceId && s.IsPublic &&
                s.ArchivedAt == null && (EF.Functions.Collate(s.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.BaselineVersion + "!" ||
                EF.Functions.Collate(s.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.ServiceHistoryVersion + "!" || EF.Functions.Collate(s.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.ServiceHistoryDetailsVersion + "!")))
        });

    private static PublishedGroupSummary? MapGroup(GroupSummaryRow row) =>
        row.Group.PublicPolicyVersion == PublicationPolicy.BaselineVersion && PublicationPolicy.TryValidateName(row.Group.Name, out string name)
            ? new(row.Group.Id, name, row.DeviceCount, row.ServiceCount, Convert.ToBase64String(row.Group.Version)) : null;

    private sealed class GroupSummaryRow
    {
        public Group Group { get; init; } = null!;
        public int DeviceCount { get; init; }
        public int ServiceCount { get; init; }
    }

    public async Task<PublicPage<PublishedDevicePolicy>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken token)
    {
        ValidatePage(page);
        if (groupId is { } requestedGroup && await GroupAsync(requestedGroup, token) is null) return new([], page, false);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Device> devices = PublicDevices(db, groupId);
        if (!string.IsNullOrWhiteSpace(search)) devices = devices.Where(d => d.Name.Contains(search));
        IQueryable<DeviceRow> query = from d in devices
            join item in db.PublicTemplates.AsNoTracking().Where(t => !t.IsRetired) on d.PublicTemplateId equals (Guid?)item.Id into templates
            from t in templates.DefaultIfEmpty()
            where (d.PublicTemplateId == null && EF.Functions.Collate(d.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.BaselineVersion + "!") ||
                (t != null && EF.Functions.Collate(d.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.TemplateVersion + "!")
            orderby d.Name, d.RowId
            select new DeviceRow(d, t);
        DeviceRow[] rows = await query.Skip((page - 1) * PageSize).Take(PageSize + 1).ToArrayAsync(token);
        PublishedDevicePolicy[] items = rows.Select(x => MapDevice(x.Device, x.Template)).OfType<PublishedDevicePolicy>().ToArray();
        return new(items.Take(PageSize).ToArray(), page, rows.Length > PageSize);
    }

    public async Task<PublicPage<PublishedServicePolicy>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken token)
    {
        ValidatePage(page);
        if (groupId is { } requestedGroup && await GroupAsync(requestedGroup, token) is null) return new([], page, false);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<ApplicationService> services = db.ApplicationServices.AsNoTracking().Where(s => s.IsPublic && s.ArchivedAt == null &&
            (EF.Functions.Collate(s.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.BaselineVersion + "!" || EF.Functions.Collate(s.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.ServiceHistoryVersion + "!" ||
             EF.Functions.Collate(s.PublicPolicyVersion + "!", "Latin1_General_100_BIN2") == PublicationPolicy.ServiceHistoryDetailsVersion + "!"));
        if (groupId is { } group)
            services = services.Where(s => db.ServiceGroups.Any(m => m.ServiceId == s.Id && m.GroupId == group) &&
                db.Groups.Any(g => g.Id == group && g.IsPublic && g.PublicPolicyVersion == PublicationPolicy.BaselineVersion));
        if (!string.IsNullOrWhiteSpace(search)) services = services.Where(s => s.DisplayName.Contains(search));
        ApplicationService[] rows = await services.OrderBy(s => s.DisplayName).ThenBy(s => s.RowId)
            .Skip((page - 1) * PageSize).Take(PageSize + 1).ToArrayAsync(token);
        PublishedServicePolicy[] items = rows.Select(MapService).OfType<PublishedServicePolicy>().ToArray();
        return new(items.Take(PageSize).ToArray(), page, rows.Length > PageSize);
    }

    private static void ValidatePage(int page)
    {
        if (page is < 1 or > int.MaxValue / PageSize) throw new ArgumentOutOfRangeException(nameof(page));
    }

    public async Task<PublishedGroupPolicy?> GroupAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        Group? group = await PublicGroups(db).SingleOrDefaultAsync(g => g.Id == id, token);
        if (group is null || group.PublicPolicyVersion != PublicationPolicy.BaselineVersion ||
            !PublicationPolicy.TryValidateName(group.Name, out string name)) return null;
        return new(group.Id, name, Convert.ToBase64String(group.Version));
    }

    public async Task<PublishedDevicePolicy?> DeviceAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        DeviceRow? row = await (from d in PublicDevices(db, null)
            join item in db.PublicTemplates.AsNoTracking().Where(t => !t.IsRetired) on d.PublicTemplateId equals (Guid?)item.Id into templates
            from t in templates.DefaultIfEmpty()
            where d.Id == id
            select new DeviceRow(d, t)).SingleOrDefaultAsync(token);
        return row is null ? null : MapDevice(row.Device, row.Template);
    }

    private static PublishedDevicePolicy? MapDevice(Device device, PublicTemplate? template)
    {
        if (!PublicationPolicy.TryValidateName(device.Name, out string name)) return null;
        if (device.PublicPolicyVersion == PublicationPolicy.TemplateVersion && device.PublicTemplateId is { } templateId)
        {
            if (template is null || template.Id != templateId) return null;
        }
        else if (device.PublicPolicyVersion != PublicationPolicy.BaselineVersion || device.PublicTemplateId is not null) return null;
        return new(device.Id, name, device.Address, device.IsEnabled && device.Address.Length > 0, template?.ShowLatency ?? true, template?.ShowObservedAt ?? true,
            device.PublicSince == Device.PendingPublicSince ? null : device.PublicSince, template?.HistoryDays ?? 0,
            template?.HistorySince == PublicTemplate.PendingHistorySince ? null : template?.HistorySince,
            Convert.ToBase64String(device.Version), template is null ? null : Convert.ToBase64String(template.Version));
    }

    public async Task<PublishedServicePolicy?> ServiceAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        ApplicationService? service = await db.ApplicationServices.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && s.IsPublic && s.ArchivedAt == null, token);
        return service is null ? null : MapService(service);
    }

    private static PublishedServicePolicy? MapService(ApplicationService service)
    {
        if (service.PublicPolicyVersion is not (PublicationPolicy.BaselineVersion or PublicationPolicy.ServiceHistoryVersion or PublicationPolicy.ServiceHistoryDetailsVersion) ||
            !PublicationPolicy.TryValidateName(service.DisplayName, out string name)) return null;
        return new(service.Id, name, service.PublicPolicyVersion,
            service.PublicSince == DateTimeOffset.MaxValue ? null : service.PublicSince, Convert.ToBase64String(service.Version));
    }
}
