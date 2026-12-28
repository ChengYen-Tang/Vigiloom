using Microsoft.AspNetCore.DataProtection;
using Vigiloom.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Application.Publishing;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Owns device state and SQL transactions. Callers must authorize the current principal.</summary>
public sealed class DeviceManagement(IDbContextFactory<ResourcesDbContext> contexts, TimeProvider clock, IOperationAuditWriter<OperationAudit>? audit = null,
    ILogger<DeviceManagement>? logger = null, DeviceChangeOutbox? changes = null, GroupAuditOutbox? groupAudit = null, ResourceWork? work = null,
    IDataProtectionProvider? protection = null) : IDeviceManagement
{
    public const int PageSize = 50;
    public const int MaxAdditionalTargets = 16;

    public Task<DevicePage> ListAsync(string? search, string? sort, bool descending, bool archived, int page, CancellationToken token, Guid? groupId = null, bool excludeSelf = false) =>
        ListCoreAsync(search, sort, descending, archived, page, PageSize, token, groupId, excludeSelf);

    /// <summary>Reads bounded batches for the authenticated monitoring overview.</summary>
    public Task<DevicePage> ListForOverviewAsync(int page, CancellationToken token, Guid? groupId = null, bool excludeSelf = false) =>
        ListCoreAsync(null, "name", false, false, page, DeviceOverviewPage.MaximumPageSize, token, groupId, excludeSelf);

    public async Task<DeviceOverviewPage> ReadMonitoringOverviewAsync(int page, CancellationToken token, Guid? groupId = null, bool excludeSelf = false)
    {
        const int pageSize = DeviceOverviewPage.MaximumPageSize;
        page = Math.Clamp(page, 1, int.MaxValue / pageSize);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Device> pageDevices = ScopedDevices(db, false, groupId, excludeSelf)
            .OrderBy(device => device.Name).ThenBy(device => device.RowId).Skip((page - 1) * pageSize).Take(pageSize + 1);
        OverviewDevice[] candidates = await (from device in pageDevices
            join agent in db.Agents.AsNoTracking().Where(item => item.RevokedAt == null)
                on new { DeviceId = device.Id, Generation = device.AgentAuthorizationGeneration }
                equals new { agent.DeviceId, Generation = agent.DeviceGeneration } into registrations
            from agent in registrations.DefaultIfEmpty()
            orderby device.Name, device.RowId
            select new OverviewDevice(device.Id, device.Name, device.Address, device.DeepMonitoring, device.IsEnabled,
                device.Version, device.AgentAuthorizationGeneration, device.EsxiCredentials != null,
                agent == null ? null : new AgentRegistrationSummary(agent.Id, agent.DeviceGeneration, agent.CreatedAt, null)))
            .ToArrayAsync(token);
        int deviceCount = Math.Min(candidates.Length, pageSize);
        Guid[] enabled = candidates.Take(pageSize).Where(device => device.Enabled).Select(device => device.Id).ToArray();
        DeviceTarget[] targets = enabled.Length == 0 ? [] : await db.DeviceTargets.AsNoTracking()
            .Where(target => enabled.Contains(target.DeviceId)).OrderBy(target => target.Address).ToArrayAsync(token);
        ILookup<Guid, string> byDevice = targets.ToLookup(target => target.DeviceId, target => target.Address);
        DeviceOverviewItem[] items = new DeviceOverviewItem[deviceCount];
        for (int i = 0; i < items.Length; i++)
        {
            OverviewDevice device = candidates[i];
            DeviceAgentOverview? agent = device.DeepMonitoring
                ? new(new DeviceAgentState(device.Id, device.AgentGeneration, device.Enabled), device.Registration) : null;
            items[i] = new(device.Id, device.Name, device.Address, byDevice[device.Id].ToArray(), device.DeepMonitoring,
                device.Enabled, device.Version, agent, device.IsEsxi);
        }
        return new(items, page, pageSize, HasMore: candidates.Length > pageSize);
    }

    private async Task<DevicePage> ListCoreAsync(string? search, string? sort, bool descending, bool archived, int page, int pageSize, CancellationToken token, Guid? groupId = null, bool excludeSelf = false)
    {
        page = Math.Clamp(page, 1, int.MaxValue / pageSize);
        search = search?.Trim();
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Device> query = ScopedDevices(db, archived, groupId, excludeSelf);
        if (!string.IsNullOrEmpty(search)) query = query.Where(x => x.Name.Contains(search) || x.Address.Contains(search) ||
            db.DeviceTargets.Any(t => t.DeviceId == x.Id && t.Address.Contains(search)));
        int total = await query.CountAsync(token);
        IOrderedQueryable<Device> ordered = (sort, descending) switch
        {
            ("address", false) => query.OrderBy(x => x.Address),
            ("address", true) => query.OrderByDescending(x => x.Address),
            ("created", false) => query.OrderBy(x => x.CreatedAt),
            ("created", true) => query.OrderByDescending(x => x.CreatedAt),
            (_, true) => query.OrderByDescending(x => x.Name),
            _ => query.OrderBy(x => x.Name)
        };
        List<Device> devices = await ordered.ThenBy(x => x.RowId).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(token);
        Guid[] ids = devices.Select(x => x.Id).ToArray();
        List<DeviceTarget> targets = await db.DeviceTargets.AsNoTracking().Where(x => ids.Contains(x.DeviceId)).OrderBy(x => x.Address).ToListAsync(token);
        ILookup<Guid, string> lookup = targets.ToLookup(x => x.DeviceId, x => x.Address);
        return new DevicePage(devices.Select(x => Map(x, lookup[x.Id])).ToArray(), page, pageSize, total);
    }

    internal static IQueryable<Device> ScopedDevices(ResourcesDbContext db, bool archived, Guid? groupId, bool excludeSelf)
    {
        IQueryable<Device> devices = db.Devices.AsNoTracking().Where(device => device.IsArchived == archived);
        if (groupId is { } id)
            return devices.Where(device => db.DeviceGroups.Any(member => member.GroupId == id && member.DeviceId == device.Id));
        return excludeSelf ? devices.Where(device => !db.DeviceGroups.Any(member => member.DeviceId == device.Id &&
            db.Groups.Any(group => group.Id == member.GroupId && group.Name == SelfServiceRegistration.GroupName))) : devices;
    }

    private sealed record OverviewDevice(Guid Id, string Name, string Address, bool DeepMonitoring, bool Enabled,
        byte[] Version, long AgentGeneration, bool IsEsxi, AgentRegistrationSummary? Registration);

    public async Task<DeviceDetails?> GetAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        Device? device = await db.Devices.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
        if (device is null) return null;
        string[] targets = await db.DeviceTargets.AsNoTracking().Where(x => x.DeviceId == id).OrderBy(x => x.Address).Select(x => x.Address).ToArrayAsync(token);
        AdapterPlan? plan = AdapterPlan.Read(device.AdapterPlanJson);
        return Map(device, targets) with
        {
            Adapters = await NetworkInventory.ReadAsync(db, device, token),
            Follow = plan?.Selection,
            ManualTargets = plan?.ManualTargets
        };
    }

    public Task<IReadOnlyList<DeviceDetails>> FindAddressMatchesAsync(string address, Guid? excludeId, CancellationToken token) =>
        FindAddressMatchesAsync([address], excludeId, token);

    public async Task<IReadOnlyList<DeviceDetails>> FindAddressMatchesAsync(IEnumerable<string> addresses, Guid? excludeId, CancellationToken token)
    {
        string?[] normalized = addresses.Take(MaxAdditionalTargets + 1).Select(value => TargetAddress.TryNormalize(value, out string? result) ? result : null)
            .Where(value => value is not null).Distinct(StringComparer.Ordinal).ToArray();
        if (normalized.Length == 0) return [];
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        List<Device> devices = await db.Devices.AsNoTracking().Where(x => !x.IsArchived && x.Id != excludeId &&
            (normalized.Contains(x.Address) || db.DeviceTargets.Any(t => t.DeviceId == x.Id && normalized.Contains(t.Address))))
            .OrderBy(x => x.Name).ThenBy(x => x.RowId).Take(10).ToListAsync(token);
        return devices.Select(x => Map(x, [])).ToArray();
    }

    public async Task<DeviceResult> CreateAsync(DeviceInput input, Guid actor, CancellationToken token)
    {
        Validation? validation = Validate(input, allowPublic: true);
        if (input.Follow is { AdapterIds.Length: > 0 }) validation.Errors["follow"] = ["請先安裝 Agent。"];
        if (input.GroupEdits is { } edits && (edits.Add is null || edits.Remove is not { Length: 0 } || edits.Add.Contains(Guid.Empty)))
            validation.Errors["groups"] = ["所選群組無效，請重新整理後再試。"];
        if (input.Public && audit is null) validation.Errors["public"] = ["公開設定目前無法使用。"];
        if (actor == Guid.Empty) throw new ArgumentException("An authenticated actor is required.", nameof(actor));
        if (validation.Errors.Count != 0) return new(DeviceResultStatus.Invalid, Errors: validation.Errors);
        DateTimeOffset now = clock.GetUtcNow();
        Device? device = new(validation.Name, validation.Address, input.DeepMonitoring, now);
        if (input.Esxi is { } login)
            device.EsxiCredentials = EsxiCredentials.Seal(protection!, device.Id, validation.Address, login);
        if (!input.Enabled) device.Update(validation.Name, validation.Address, input.DeepMonitoring, false, now);
        if (input.Public) device.SetPublication(true, input.PublicPolicyVersion, now);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        db.Devices.Add(device);
        db.DeviceTargets.AddRange(validation.Targets.Select(address => new DeviceTarget(device.Id, address)));
        db.DeviceAudits.Add(new DeviceAudit(device.Id, actor, "created", now));
        if (input.GroupEdits is { } membership && !await ApplyGroupEditsAsync(db, device.Id, membership, actor, now, token))
            return new(DeviceResultStatus.Invalid, Errors: new Dictionary<string, string[]> { ["groups"] = ["所選群組無效，請重新整理後再試。"] });
        await db.SaveChangesAsync(token);
        if (input.Public)
        {
            await audit!.AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
                new OperationAudit(actor, device.Id, now.ToUniversalTime(), new PublicationChanged(PublicationResourceKind.Device, false, true, false)), token);
        }
        if (changes is null) await tx.CommitAsync(token);
        else await changes.CommitAsync(db, device, token);
        byte[]? confirmed = input.Public ? await DevicePublicationPeriod.ConfirmAsync(contexts, device.Id, device.Version, logger, token) : null;
        DeviceDetails? result = Map(device, validation.Targets);
        if (confirmed is not null) result = result with { Version = Convert.ToBase64String(confirmed) };
        return new(DeviceResultStatus.Success, result);
    }

    public async Task<DeviceResult> UpdateAsync(Guid id, DeviceInput input, Guid actor, CancellationToken token)
    {
        Validation? validation = Validate(input);
        if (input.GroupEdits is { } edits && (edits.Add is null || edits.Remove is null ||
            edits.Add.Contains(Guid.Empty) || edits.Remove.Contains(Guid.Empty) || edits.Add.Intersect(edits.Remove).Any()))
            validation.Errors["groups"] = ["所選群組無效，請重新整理後再試。"];
        if (!TryVersion(input.Version, out byte[]? version)) validation.Errors["version"] = ["請重新整理後再試。"];
        if (actor == Guid.Empty) throw new ArgumentException("An authenticated actor is required.", nameof(actor));
        if (validation.Errors.Count != 0) return new(DeviceResultStatus.Invalid, Errors: validation.Errors);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Device? device = await db.Devices.SingleOrDefaultAsync(x => x.Id == id, token);
        if (device is null) return new(DeviceResultStatus.NotFound);
        if (device.IsArchived) return new(DeviceResultStatus.Conflict);
        if (device.EsxiCredentials is not null && (input.DeepMonitoring || input.Esxi is null && device.Address != validation.Address) ||
            input.Esxi is not null && device.DeepMonitoring)
            return new(DeviceResultStatus.Invalid, Errors: new Dictionary<string, string[]> { ["esxi"] = ["Check monitoring mode and supply credentials for a changed ESXi address."] });
        if (input.Esxi is { } login)
            device.EsxiCredentials = EsxiCredentials.Seal(protection!, device.Id, validation.Address, login);
        if (device.IsPublic && input.Publication is not { Public: false } && device.Name != validation.Name && !PublicationPolicy.TryValidateName(validation.Name, out _))
        {
            validation.Errors["name"] = ["公開設備的名稱不能包含 IP 位址或控制字元。"];
            return new(DeviceResultStatus.Invalid, Errors: validation.Errors);
        }
        db.Entry(device).Property(x => x.Version).OriginalValue = version;
        AdapterPlan? prior = AdapterPlan.Read(device.AdapterPlanJson);
        AdapterSelection? selection = input.Follow ?? prior?.Selection;
        NetworkAdapterInfo[] adapters = [];
        AdapterPlan? plan = null;
        if (selection is not null && selection.AdapterIds is not { Length: 0 })
        {
            adapters = await NetworkInventory.ReadAsync(db, device, token, forUpdate: true);
            HashSet<string> available = adapters.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            if (prior is not null) available.UnionWith(prior.Selection.AdapterIds);
            if (!input.DeepMonitoring || selection.AdapterIds is null || selection.AdapterIds.Any(id => !available.Remove(id)))
                return new(DeviceResultStatus.Invalid, Errors: new Dictionary<string, string[]> { ["follow"] = ["請重新選取網路介面卡。"] });
            string[] manual = input.Follow is null && prior is not null ? prior.ManualTargets : [validation.Address, .. validation.Targets];
            plan = new AdapterPlan(selection, manual, new()).Resolve(adapters);
            validation.Address = plan.ByAddress.Keys.FirstOrDefault() ?? "";
            validation.Targets.Clear();
            validation.Targets.AddRange(plan.ByAddress.Keys.Skip(1));
        }
        device.AdapterPlanJson = plan is null ? null : System.Text.Json.JsonSerializer.Serialize(plan);
        await NetworkInventory.ReplaceTargetsAsync(db, id, validation.Targets, token);
        DateTimeOffset now = clock.GetUtcNow();
        device.Update(validation.Name, validation.Address, input.DeepMonitoring, input.Enabled, now);
        PublicationSettingAudit? publicationAudit = null;
        if (input.Publication is { } publication)
        {
            if (work is null) return new(DeviceResultStatus.Conflict);
            PublicationSettingsManager.DeviceEdit edit = PublicationSettingsManager.ApplyDevice(device, publication, actor, now);
            if (edit.Status == PublicationSaveStatus.Invalid) return new(DeviceResultStatus.Invalid,
                Errors: new Dictionary<string, string[]> { ["public"] = ["公開設定或設備名稱無效。"] });
            if (edit.Status != PublicationSaveStatus.Updated) return new(DeviceResultStatus.Conflict);
            publicationAudit = edit.Audit;
        }
        db.DeviceAudits.Add(new DeviceAudit(id, actor, "updated", now));
        try
        {
            if (input.GroupEdits is { } membership && !await ApplyGroupEditsAsync(db, id, membership, actor, now, token))
                return new(DeviceResultStatus.Conflict);
            await db.SaveChangesAsync(token);
            if (publicationAudit is not null) await work!.PublishAsync(db, publicationAudit, token);
            if (changes is null) await transaction.CommitAsync(token);
            else await changes.CommitAsync(db, device, token);
        }
        catch (DbUpdateConcurrencyException) { return new(DeviceResultStatus.Conflict); }
        DeviceDetails result = Map(device, validation.Targets) with
        {
            Adapters = adapters, Follow = plan?.Selection, ManualTargets = plan?.ManualTargets
        };
        if (device.PublicSince == Device.PendingPublicSince &&
            await DevicePublicationPeriod.ConfirmAsync(contexts, id, device.Version, logger, token) is byte[] confirmed)
            result = result with { Version = Convert.ToBase64String(confirmed) };
        return new(DeviceResultStatus.Success, result);
    }

    private async Task<bool> ApplyGroupEditsAsync(ResourcesDbContext db, Guid deviceId, DeviceGroupEdits edits,
        Guid actor, DateTimeOffset now, CancellationToken token)
    {
        HashSet<Guid> additions = edits.Add.ToHashSet();
        Guid[] ids = additions.Union(edits.Remove).ToArray();
        if (ids.Length == 0) return true;
        Group[] groups = await db.Groups.FromSqlRaw("SELECT * FROM [resources].[Groups] WITH (UPDLOCK, HOLDLOCK)")
            .Where(group => ids.Contains(group.Id)).OrderBy(group => group.Id).ToArrayAsync(token);
        if (groups.Length != ids.Length) return false;
        Dictionary<Guid, DeviceGroup> links = await db.DeviceGroups.Where(link => link.DeviceId == deviceId && ids.Contains(link.GroupId))
            .ToDictionaryAsync(link => link.GroupId, token);
        foreach (Group? group in groups)
        {
            bool adding = additions.Contains(group.Id);
            if (links.TryGetValue(group.Id, out DeviceGroup? link) == adding) continue;
            if (adding) db.DeviceGroups.Add(new DeviceGroup(group.Id, deviceId));
            else db.DeviceGroups.Remove(link!);
            group.Touch(now);
            db.Entry(group).Property(g => g.UpdatedAt).IsModified = true;
            OperationAudit entry = new(actor, group.Id, now, new GroupChanged(GroupAction.DevicesChanged, adding ? 1 : 0, adding ? 0 : 1));
            await (groupAudit ?? throw new InvalidOperationException("A group audit writer is required.")).AppendAsync(db, entry, token);
        }
        return true;
    }

    public async Task<DeviceResult> SetArchivedAsync(Guid id, bool archive, string? expectedVersion, Guid actor, CancellationToken token)
    {
        if (actor == Guid.Empty) throw new ArgumentException("An authenticated actor is required.", nameof(actor));
        if (!TryVersion(expectedVersion, out byte[]? version)) return new(DeviceResultStatus.Invalid, Errors: new Dictionary<string, string[]> { ["version"] = ["請重新整理後再試。"] });
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Device? device = await db.Devices.SingleOrDefaultAsync(x => x.Id == id, token);
        if (device is null) return new(DeviceResultStatus.NotFound);
        if (device.IsArchived == archive) return new(DeviceResultStatus.Conflict);
        db.Entry(device).Property(x => x.Version).OriginalValue = version;
        DateTimeOffset now = clock.GetUtcNow();
        if (archive) device.Archive(now); else device.Restore(now);
        db.DeviceAudits.Add(new DeviceAudit(id, actor, archive ? "archived" : "restored", now));
        try
        {
            await db.SaveChangesAsync(token);
            if (changes is null) await transaction.CommitAsync(token);
            else await changes.CommitAsync(db, device, token);
        }
        catch (DbUpdateConcurrencyException) { return new(DeviceResultStatus.Conflict); }
        string[] targets = await db.DeviceTargets.AsNoTracking().Where(x => x.DeviceId == id).OrderBy(x => x.Address).Select(x => x.Address).ToArrayAsync(token);
        return new(DeviceResultStatus.Success, Map(device, targets));
    }

    private static DeviceDetails Map(Device device, IEnumerable<string> targets) => new(device.Id, device.Name, device.Address,
        targets.ToArray(), device.DeepMonitoring, device.IsEnabled, device.IsArchived, device.CreatedAt, device.UpdatedAt, Convert.ToBase64String(device.Version))
        { IsEsxi = device.EsxiCredentials is not null };

    internal static bool TryVersion(string? text, out byte[] version)
    {
        version = [];
        if (string.IsNullOrEmpty(text)) return false;
        try { version = Convert.FromBase64String(text); return version.Length == 8; }
        catch (FormatException) { return false; }
    }

    private Validation Validate(DeviceInput input, bool allowPublic = false)
    {
        Validation? result = new();
        if (input.Esxi is { } login && (protection is null || !login.IsValid() || input.DeepMonitoring || input.Follow is not null))
            result.Errors["esxi"] = ["Supply valid ESXi credentials without Agent monitoring."];
        result.Name = input.Name?.Trim() ?? "";
        if (input.Public && (!allowPublic || input.PublicPolicyVersion != PublicationPolicy.BaselineVersion || !PublicationPolicy.TryValidateName(result.Name, out _)))
            result.Errors["public"] = ["請確認設備公開設定，公開的設備名稱不能包含 IP 位址或控制字元。"];
        if (result.Name.Length is 0 or > 256) result.Errors["name"] = ["請輸入 1 至 256 個字元的設備名稱。"];
        if (!TargetAddress.TryNormalize(input.Address, out string? address)) result.Errors["address"] = ["請輸入有效的 IPv4、IPv6 或 DNS 名稱。"];
        result.Address = address;
        string[] targets = input.AdditionalTargets ?? [];
        if (targets.Length > MaxAdditionalTargets) result.Errors["additionalTargets"] = [$"額外目標最多 {MaxAdditionalTargets} 個。"];
        else
        {
            HashSet<string>? unique = new(StringComparer.Ordinal);
            if (address.Length != 0) unique.Add(address);
            foreach (string? target in targets)
            {
                if (!TargetAddress.TryNormalize(target, out string? normalized) || !unique.Add(normalized))
                {
                    result.Errors["additionalTargets"] = ["額外目標須為有效且不重複的 IPv4、IPv6 或 DNS 名稱。"];
                    break;
                }
                result.Targets.Add(normalized);
            }
        }
        return result;
    }

    private sealed class Validation
    {
        public string Name { get; set; } = "";
        public string Address { get; set; } = "";
        public List<string> Targets { get; } = [];
        public Dictionary<string, string[]> Errors { get; } = [];
    }
}
