using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Infrastructure.Clients.Platform;
using Vigiloom.Infrastructure.Clients.HostMonitoring;

namespace Vigiloom.Infrastructure.Clients.Overview;


/// <summary>Combines independent source states without transferring an unbounded inventory to the browser.</summary>
public sealed class WorkspaceOverviewReader(IDeviceManagement devices, IPingStatusReader ping, IAgentOverviewReader agents, IGroupManagement groups, IServiceMembership services,
    PublicObservationClient observation, TimeProvider clock, ILogger<WorkspaceOverviewReader> logger, RemoteNotificationReader notifications,
    RemoteHostMetrics metrics)
{
    private const int DisplayLimit = 10;

    public async Task<WorkspaceOverview> ReadAsync(CancellationToken token, Guid? groupId = null, bool includeGroups = true, int? dashboardHours = null)
    {
        DateTimeOffset until = clock.GetUtcNow();
        DateTimeOffset from = until.AddHours(dashboardHours == 1 ? -1 : -24);
        Dictionary<Guid, string>? deviceNames = dashboardHours.HasValue ? [] : null;
        Dictionary<Guid, string>? serviceNames = dashboardHours.HasValue ? [] : null;
        Dictionary<Guid, Guid> hosts = [];
        bool missingBindings = false;
        Task<(WorkspaceSection Ping, WorkspaceSection Agents)> deviceSections = ReadDeviceSectionsAsync(token, groupId, includeHighlights: true,
            collect: deviceNames is null ? null : (device, _) =>
            {
                deviceNames[device.Id] = device.Name;
                if (!device.Enabled || !device.DeepMonitoring) return;
                if (device.Agent is null) missingBindings = true;
                else if (device.Agent.Registration is { RevokedAt: null } registration) hosts[registration.Id] = device.Id;
            });
        Task<WorkspaceSection> applicationSection = ReadApplicationSectionAsync(token, groupId, includeHighlights: true,
            collect: serviceNames is null ? null : (service, _) => serviceNames[service.Id] = service.Name);
        await Task.WhenAll(deviceSections, applicationSection);
        (WorkspaceSection pingSection, WorkspaceSection agentSection) = await deviceSections;
        WorkspaceSection serviceSection = await applicationSection;
        if (deviceNames is not null && serviceNames is not null)
        {
            List<ServiceStability>? stability = [];
            Task<WorkspaceSection> pingHistory = WithChangesAsync(pingSection, deviceNames, notifications.PingChangesAsync, from, until, token);
            Task<WorkspaceSection> serviceHistory = WithChangesAsync(serviceSection, serviceNames, ReadServices, from, until, token);
            Task<HostLoad[]?> loads = pingSection.Unavailable || missingBindings ? Task.FromResult<HostLoad[]?>(null) :
                ReadLoadsAsync(hosts, deviceNames, from, until, token);
            await Task.WhenAll(pingHistory, serviceHistory, loads);
            serviceSection = await serviceHistory;
            return new(await pingHistory, agentSection, serviceSection, [], false, clock.GetUtcNow())
            {
                Insights = new(from, until, hosts.Count, await loads, serviceSection.ChangesUnavailable ? null : stability)
            };

            async Task<MonitoringChange[]> ReadServices(MonitoringChangeQuery query, CancellationToken cancellation)
            {
                ServiceSummary summary = await observation.SummaryAsync(query, cancellation);
                if (summary.Stability is null) stability = null;
                else if (stability is not null)
                    foreach (ServiceStability row in summary.Stability)
                        if (serviceNames.TryGetValue(row.Id, out string? name)) stability.Add(row with { Name = name });
                return summary.Changes;
            }
        }
        IReadOnlyList<WorkspaceGroup> groupItems = [];
        bool groupError = false;
        if (groupId.HasValue || !includeGroups) return new(pingSection, agentSection, serviceSection, [], false, clock.GetUtcNow());
        try
        {
            GroupPage page = await groups.ListAsync(null, 1, token);
            groupItems = page.Items.Take(DisplayLimit).Select(x => new WorkspaceGroup(x.Id, x.Name, x.DeviceCount, x.ServiceCount)).ToArray();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "Unable to load workspace groups"); groupError = true; }
        return new(pingSection, agentSection, serviceSection, groupItems, groupError, clock.GetUtcNow());
    }

    private async Task<HostLoad[]?> ReadLoadsAsync(Dictionary<Guid, Guid> hosts, Dictionary<Guid, string> names,
        DateTimeOffset from, DateTimeOffset until, CancellationToken token)
    {
        try
        {
            List<HostLoad> result = [];
            foreach (Guid[] batch in hosts.Keys.Chunk(MonitoringChangeQuery.BatchSize))
            {
                HashSet<Guid> requested = batch.Select(id => hosts[id]).ToHashSet();
                foreach (HostLoad row in await metrics.ReadLoadsAsync(new(batch, from, until), token))
                    if (requested.Remove(row.DeviceId)) result.Add(row with { Name = names[row.DeviceId] });
            }
            return result.ToArray();
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not load host performance for the overview.");
            return null;
        }
    }

    private async Task<WorkspaceSection> WithChangesAsync(WorkspaceSection section, Dictionary<Guid, string> names,
        Func<MonitoringChangeQuery, CancellationToken, Task<MonitoringChange[]>> read, DateTimeOffset from, DateTimeOffset until, CancellationToken token)
    {
        if (section.Unavailable) return section with { ChangesUnavailable = true };
        List<MonitoringChange> recent = new(3);
        try
        {
            foreach (Guid[] batch in names.Keys.Chunk(MonitoringChangeQuery.BatchSize))
            {
                MonitoringChange[] changes = await read(new(batch, from, until), token);
                foreach (MonitoringChange change in changes)
                    if (names.TryGetValue(change.Id, out string? name) && change.At < until)
                        KeepChange(recent, change with { Name = name });
            }
            return section with { RecentChanges = recent };
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not read monitoring changes.");
            return section with { ChangesUnavailable = true };
        }
    }

    public async Task<(WorkspaceSection Ping, WorkspaceSection Agents)> ReadDeviceSectionsAsync(CancellationToken token, Guid? groupId = null, bool includeHighlights = false,
        Action<DeviceOverviewItem, PingOverviewStatus?>? collect = null)
    {
        try { return await ReadDevicesAsync(token, groupId, includeHighlights, collect); }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Unable to load device overview");
            return (Empty(true), Empty(true));
        }
    }

    public async Task<WorkspaceSection> ReadApplicationSectionAsync(CancellationToken token, Guid? groupId = null, bool includeHighlights = false,
        Action<GroupService, PublicHealthOverview>? collect = null)
    {
        try { return await ReadServicesAsync(token, groupId, includeHighlights, collect); }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Unable to load service overview");
            return Empty(true);
        }
    }

    private async Task<(WorkspaceSection Ping, WorkspaceSection Agents)> ReadDevicesAsync(CancellationToken token, Guid? groupId, bool includeHighlights,
        Action<DeviceOverviewItem, PingOverviewStatus?>? collect)
    {
        List<WorkspaceItem> pingItems = new();
        List<WorkspaceItem> agentItems = new();
        List<MonitoringChange> agentChanges = new(3);
        DateTimeOffset now = clock.GetUtcNow();
        int pingCount = 0; int pingAttention = 0; int agentCount = 0; int agentAttention = 0;
        int pingAffected = 0, agentAffected = 0, pingHealthy = 0, agentHealthy = 0;
        bool agentUnavailable = false;
        await foreach (DeviceOverviewPage batch in ReadDevicePagesAsync(groupId, groupId is null, token))
        {
            PingDeviceSnapshot[] snapshots = batch.Items.Where(x => x.Enabled).Select(x => new PingDeviceSnapshot(x.Id,
                x.Version, new[] { x.Address }.Concat(x.AdditionalTargets).ToArray())).ToArray();
            DeviceOverviewItem[] agentDevices = agentUnavailable ? [] : batch.Items.Where(x => x.DeepMonitoring).ToArray();
            IReadOnlyDictionary<Guid, PingOverviewStatus> pingStates;
            IReadOnlyDictionary<Guid, AgentConnectionStatus>? agentStates = null;
            if (agentDevices.Length == 0)
                pingStates = await ping.GetOverviewAsync(snapshots, token);
            else
            {
                using CancellationTokenSource agentRead = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task<IReadOnlyDictionary<Guid, PingOverviewStatus>> pingRead = ping.GetOverviewAsync(snapshots, token);
                Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>?> agentTask = ReadAgentConnectionsAsync(agentDevices, agentRead.Token);
                try { pingStates = await pingRead; }
                catch
                {
                    await agentRead.CancelAsync();
                    try { await agentTask; }
                    catch (OperationCanceledException) when (agentRead.IsCancellationRequested) { }
                    throw;
                }
                agentStates = await agentTask;
                agentUnavailable = agentStates is null;
            }
            foreach (DeviceOverviewItem device in batch.Items)
            {
                pingCount++;
                PingOverviewStatus? status = device.Enabled ? pingStates.GetValueOrDefault(device.Id) : null;
                int pingPriority = device.Enabled ? PingOverviewStatus.Priority(status?.State ?? Reachability.Unknown) : 3;
                if (pingPriority < 2) pingAttention++;
                if (pingPriority == 0) pingAffected++;
                if (pingPriority == 2) pingHealthy++;
                collect?.Invoke(device, status);
                if (includeHighlights) Keep(pingItems, new(device.Id, device.Name, status?.Target ?? device.Address,
                    status?.DisplayState ?? (device.Enabled ? "尚無量測資料" : "已停用"), status?.MeasuredAt, pingPriority));
                if (!device.DeepMonitoring || agentStates is null || !agentStates.TryGetValue(device.Id, out AgentConnectionStatus? agent)) continue;
                agentCount++;
                int priority = agent.State switch { AgentConnectionState.Offline => 0, AgentConnectionState.Online => 2, AgentConnectionState.Disabled => 3, _ => 1 };
                if (priority < 2) agentAttention++;
                if (priority == 0) agentAffected++;
                if (agent.State == AgentConnectionState.Online) agentHealthy++;
                if (!includeHighlights) continue;
                Keep(agentItems, new(device.Id, device.Name, device.Address, AgentName(agent.State), agent.LastHeartbeatAt, priority));
                KeepAgentChanges(agentChanges, device, agent, now);
            }
        }
        return (new(pingCount, pingAttention, pingItems) { Affected = pingAffected, Healthy = pingHealthy },
            agentUnavailable ? Empty(true) : new(agentCount, agentAttention, agentItems)
            { Affected = agentAffected, Healthy = agentHealthy, RecentChanges = agentChanges });
    }

    private static void KeepAgentChanges(List<MonitoringChange> recent, DeviceOverviewItem device, AgentConnectionStatus agent, DateTimeOffset now)
    {
        if (agent.State is not (AgentConnectionState.Online or AgentConnectionState.Offline)) return;
        if (agent.State == AgentConnectionState.Offline && agent.LastHeartbeatAt is DateTimeOffset last)
            Add(last.AddSeconds(agent.OfflineAfterSeconds), MonitoringChangeKind.AgentInterrupted);
        if (agent.Changes is not { } history) return;
        Add(history.Recovered, MonitoringChangeKind.AgentRecovered);
        Add(history.Interrupted, MonitoringChangeKind.AgentInterrupted);
        Add(history.PreviousRecovery, MonitoringChangeKind.AgentRecovered);
        Add(history.First, MonitoringChangeKind.AgentFirstOnline);

        void Add(DateTimeOffset? value, MonitoringChangeKind kind)
        {
            if (value is not DateTimeOffset at || at < now.AddDays(-1) || at > now) return;
            KeepChange(recent, new(device.Id, at, kind, device.Address, device.Name));
        }
    }

    private static void KeepChange(List<MonitoringChange> recent, MonitoringChange change)
    {
        int index = 0;
        while (index < recent.Count && (recent[index].At > change.At ||
            recent[index].At == change.At && recent[index].Id.CompareTo(change.Id) <= 0)) index++;
        if (index >= 3 || recent.Contains(change)) return;
        if (recent.Count == 3) recent.RemoveAt(2);
        recent.Insert(index, change);
    }

    private async IAsyncEnumerable<DeviceOverviewPage> ReadDevicePagesAsync(Guid? groupId, bool excludeSelf,
        [EnumeratorCancellation] CancellationToken token)
    {
        using CancellationTokenSource pageRead = CancellationTokenSource.CreateLinkedTokenSource(token);
        int page = 1;
        Task<DeviceOverviewPage>? pending = devices.ReadMonitoringOverviewAsync(page, pageRead.Token, groupId, excludeSelf);
        try
        {
            while (pending is not null)
            {
                Task<DeviceOverviewPage> current = pending;
                pending = null;
                DeviceOverviewPage batch = await current;
                if (batch.Items.Count == 0) yield break;
                // Fetch one confirmed next page while the current page reads Ping and Agent status.
                if (batch.HasNextPage())
                    pending = devices.ReadMonitoringOverviewAsync(++page, pageRead.Token, groupId, excludeSelf);
                yield return batch;
            }
        }
        finally
        {
            if (pending is not null)
            {
                await pageRead.CancelAsync();
                try { await pending; }
                catch (Exception) { /* The consumer abandoned the prefetched page. */ }
            }
        }
    }

    private async Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>?> ReadAgentConnectionsAsync(DeviceOverviewItem[] devices, CancellationToken token)
    {
        try
        {
            return devices.All(device => device.Agent is not null)
                ? await agents.GetConnectionsAsync(Array.ConvertAll(devices, device => device.Agent!), token)
                : await agents.GetConnectionsAsync(Array.ConvertAll(devices, device => device.Id), token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Unable to load Agent overview");
            return null;
        }
    }

    public static bool IsInactive(PublicHealthOverview state) =>
        IsInactive(state.CollectionStopped, state.Status.UnknownReasons);

    public static bool IsInactive(bool stopped, ServiceHealthUnknownReason? reason) =>
        stopped || reason == ServiceHealthUnknownReason.Disabled;

    public static WorkspaceSection SummarizeApplications(IEnumerable<PublicHealthOverview> states)
    {
        ApplicationCounts counts = new();
        foreach (PublicHealthOverview state in states) counts.Add(state);
        return counts.Section([]);
    }

    private sealed class ApplicationCounts
    {
        private int total, attention, affected, healthy;

        public int Add(PublicHealthOverview state)
        {
            total++;
            if (IsInactive(state)) return 3;
            if (state.Status.State == ServiceHealthState.Healthy)
            {
                healthy++;
                return 2;
            }
            attention++;
            if (state.Status.State == ServiceHealthState.Unknown) return 1;
            affected++;
            return 0;
        }

        public WorkspaceSection Section(IReadOnlyList<WorkspaceItem> items) =>
            new(total, attention, items) { Affected = affected, Healthy = healthy };
    }

    private async Task<WorkspaceSection> ReadServicesAsync(CancellationToken token, Guid? groupId, bool includeHighlights,
        Action<GroupService, PublicHealthOverview>? collect)
    {
        List<WorkspaceItem> items = new();
        ApplicationCounts counts = new();
        for (int page = 1; ;)
        {
            GroupServiceOverviewPage batch = await services.ListForOverviewAsync(groupId, page, token);
            if (batch.Items.Count == 0) break;
            Guid[] ids = batch.Items.Select(x => x.Id).ToArray();
            IReadOnlyDictionary<Guid, PublicHealthOverview> states = await observation.StatusesAsync(ids, token);
            foreach (GroupService? service in batch.Items)
            {
                PublicHealthOverview state = states.TryGetValue(service.Id, out PublicHealthOverview? observed) ? observed :
                    new PublicHealthOverview(new ServiceHealthStatus(ServiceHealthState.Unknown, 0, 0, ServiceHealthUnknownReason.Waiting), null, false);
                int priority = counts.Add(state);
                collect?.Invoke(service, state);
                if (!includeHighlights) continue;
                string name = state.CollectionStopped ? "收集已停止" : state.Status.UnknownReasons == ServiceHealthUnknownReason.Disabled ? "健康檢查已停用" : state.Status.UnknownReasons.HasFlag(ServiceHealthUnknownReason.NotConfigured) ? "尚未設定健康檢查" : state.Status.UnknownReasons == ServiceHealthUnknownReason.Waiting ? "等待足夠的健康資料" :
                    state.Status.State switch { ServiceHealthState.Healthy => "正常", ServiceHealthState.Degraded => "降級", ServiceHealthState.Unhealthy => "異常", _ => "未知或資料不足" };
                Keep(items, new(service.Id, service.Name, service.Environment, name, state.LastEvaluatedAt, priority));
            }
            if (!batch.HasNextPage()) break;
            page = batch.NextPage();
        }
        if (includeHighlights && items.Count != 0)
        {
            try
            {
                IReadOnlyDictionary<Guid, DateTimeOffset?> times =
                    await observation.LatestTelemetryAsync(items.Select(item => item.Id).ToArray(), token);
                for (int i = 0; i < items.Count; i++)
                {
                    WorkspaceItem item = items[i];
                    bool found = times.TryGetValue(item.Id, out DateTimeOffset? last);
                    items[i] = item with { LastTelemetryAt = last, TelemetryUnavailable = !found };
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to load service telemetry reception time");
                for (int i = 0; i < items.Count; i++) items[i] = items[i] with { TelemetryUnavailable = true };
            }
        }
        return counts.Section(items);
    }

    private static string AgentName(AgentConnectionState state) => state switch
    {
        AgentConnectionState.Online => "連線中", AgentConnectionState.Offline => "離線", AgentConnectionState.Disabled => "已停用",
        AgentConnectionState.NotRegistered => "尚未註冊", AgentConnectionState.AwaitingFirstHeartbeat => "等待首次心跳",
        _ => "時鐘不確定"
    };
    private static WorkspaceSection Empty(bool unavailable = false) => new(0, 0, [], unavailable);
    private static void Keep(List<WorkspaceItem> items, WorkspaceItem item)
    {
        int index = items.Count;
        while (index > 0 && Compare(item, items[index - 1]) < 0) index--;
        if (index == DisplayLimit) return;
        if (items.Count == DisplayLimit) items.RemoveAt(DisplayLimit - 1);
        items.Insert(index, item);

        static int Compare(WorkspaceItem left, WorkspaceItem right)
        {
            int priority = left.Priority.CompareTo(right.Priority);
            if (priority != 0) return priority;
            int name = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return name != 0 ? name : left.Id.CompareTo(right.Id);
        }
    }
}
