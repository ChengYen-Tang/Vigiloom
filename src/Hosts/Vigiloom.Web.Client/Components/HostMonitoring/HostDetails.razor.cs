using Microsoft.AspNetCore.Components;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Web.Client.Components;

namespace Vigiloom.Web.Client.Components.HostMonitoring;

public partial class HostDetails
{
    [Parameter] public Guid DeviceId { get; set; }
    [Parameter, EditorRequired] public string YaraScansUrl { get; set; } = default!;
    [Parameter] public string? InitialTab { get; set; }
    [Parameter] public string? InitialSearch { get; set; }
    [Parameter] public int? InitialHours { get; set; }
    [Parameter] public Guid? OriginGroup { get; set; }
    [Parameter] public string? DeviceListQuery { get; set; }
    [Parameter] public MetricSelection? InitialMetric { get; set; }
    private static readonly (string Key, string Label)[] Tabs = [("inventory", "資產盤點"), ("metrics", "效能"), ("process", "程序與服務"), ("logs", "主機日誌"), ("detections", "行為偵測"), ("vulnerabilities", "漏洞"), ("integrity", "檔案完整性")];
    private static readonly (AgentMetricKind Kind, string Label)[] MetricKinds = Enum.GetValues<AgentMetricKind>()
        .Where(kind => kind != AgentMetricKind.CollectionUnavailable).Select(kind => (kind, HostMetricUnits.Name(kind))).ToArray();
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? activeLoad;
    private Guid loadedDevice;
    private string tab = "inventory";
    private int rangeHours = 24;
    private bool loading, unauthorized;
    private string? error;
    private IReadOnlyList<InventorySourceView> sources = [];
    private InventorySourceView? selected;
    private InventorySource selectedSource;
    private Guid? snapshotId;
    private bool usePartial = true;
    private DateTimeOffset? snapshotAt;
    private int chunkIndex;
    private InventorySnapshotChunkView? chunk;
    private HostMetricSeriesPage? metricPage;
    private HostMetricThresholdStatus? metricThreshold;
    private int metricPageNumber;
    private AgentMetricKind metricKind = AgentMetricKind.CpuTotalPercent;
    private IReadOnlyList<HostMetricSeries> series = [];
    private MetricSelection? restoreSelection;
    private int seriesIndex;
    private IReadOnlyList<TimeSeriesPoint> points = [];
    private bool metricIncomplete;
    private IReadOnlyList<HostMetricValue> metricIssues = [];
    private HostLogPage? logs;
    private readonly Stack<string?> logCursors = new();
    private string? logCursor;
    private SigmaDetectionEventPage? detectionPage;
    private SigmaDetectionGapPage? detectionGaps;
    private IocDetectionPage? iocDetections;
    private readonly Stack<string?> detectionCursors = new();
    private readonly Stack<string?> gapCursors = new();
    private string? detectionCursor, gapCursor;
    private DeviceIntegrityView? integrity;
    private IntegrityChangePage? changes;
    private readonly Stack<string?> changeCursors = new();
    private string? changeCursor;
    private Guid? baselineScopeId, baselineSnapshotId;
    private IntegritySnapshotChunkView? baseline;
    private DateTimeOffset from, until;

    protected override async Task OnParametersSetAsync()
    {
        // The same Auto component is instantiated again during activation; wait until
        // then so a large snapshot is neither queried twice nor serialized into the page.
        if (!RendererInfo.IsInteractive) { loading = true; return; }
        if (loadedDevice == DeviceId) return;
        loadedDevice = DeviceId;
        selectedSource = default;
        restoreSelection = InitialMetric;
        metricKind = restoreSelection?.Kind ?? AgentMetricKind.CpuTotalPercent;
        rangeHours = restoreSelection?.Hours ??
            (InitialTab is "logs" or "integrity" && InitialHours is 168 or 720 ? InitialHours.Value : 24);
        tab = Tabs.Any(x => x.Key == InitialTab) ? InitialTab! : "inventory";
        await ReloadAsync();
    }

    private Task ChangeTabAsync(string value, InventorySource inventorySource = default)
    {
        tab = value;
        selectedSource = inventorySource;
        if (tab != "metrics" && rangeHours > 720) rangeHours = 720;
        return ReloadAsync();
    }
    private async Task ReloadAsync()
    {
        until = DateTimeOffset.UtcNow;
        from = until.AddHours(-rangeHours);
        await RunAsync(async token =>
        {
            switch (tab)
            {
                case "inventory": case "process":
                    var inventory = await Monitoring.GetInventoryAsync(DeviceId, token);
                    token.ThrowIfCancellationRequested();
                    if (inventory is null) throw new InvalidOperationException("Device missing");
                    sources = inventory.Sources.Where(x => tab == "process" ? x.Source is >= InventorySource.HostProcesses and <= InventorySource.HostListeners : x.Source is < InventorySource.HostProcesses or > InventorySource.HostListeners).ToArray();
                    selected = selectedSource == InventorySource.HostSystem
                        ? sources.FirstOrDefault(source => source.Source == InventorySource.HostSystem)
                        : sources.FirstOrDefault();
                    if (selected is not null) { selectedSource = selected.Source; usePartial = true; await LoadSelectedAsync(token); }
                    break;
                case "metrics": await LoadMetricPageAsync(restoreSelection?.Page ?? 0, token, refreshIssues: true); break;
                case "logs":
                    logCursor = null; logCursors.Clear();
                    var firstLogs = await Monitoring.GetLogsAsync(DeviceId, from, until, null, token);
                    token.ThrowIfCancellationRequested(); logs = firstLogs ?? throw new InvalidOperationException("Device missing"); break;
                case "detections":
                    var firstDetections = await Monitoring.GetDetectionsAsync(DeviceId, from, until, null, token) ?? throw new InvalidOperationException("Device missing");
                    token.ThrowIfCancellationRequested();
                    var firstGaps = await Monitoring.GetDetectionGapsAsync(DeviceId, from, until, null, token) ?? throw new InvalidOperationException("Device missing");
                    token.ThrowIfCancellationRequested();
                    var firstIoc = await Monitoring.GetIocDetectionsAsync(DeviceId, from, until, 1, token) ?? throw new InvalidOperationException("Device missing");
                    token.ThrowIfCancellationRequested();
                    detectionCursor = gapCursor = null; detectionCursors.Clear(); gapCursors.Clear();
                    detectionPage = firstDetections; detectionGaps = firstGaps; iocDetections = firstIoc;
                    break;
                case "integrity":
                    baseline = null; baselineScopeId = baselineSnapshotId = null;
                    changeCursor = null; changeCursors.Clear();
                    var state = await Monitoring.GetIntegrityAsync(DeviceId, token);
                    var firstChanges = await Monitoring.GetIntegrityChangesAsync(DeviceId, from, until, null, token);
                    token.ThrowIfCancellationRequested(); integrity = state ?? throw new InvalidOperationException("Device missing"); changes = firstChanges ?? throw new InvalidOperationException("Device missing"); break;
            }
        });
    }
    private async Task ChangeRangeAsync(ChangeEventArgs args)
    {
        if (int.TryParse(args.Value?.ToString(), out var value) &&
            (tab == "metrics" ? metricPage is { } p && value > 0 && value <= p.RollupRetentionDays * 24 &&
                (value is 24 or 168 or 720 or 8760 || value == p.RollupRetentionDays * 24) : value is 24 or 168 or 720))
        { rangeHours = value; await ReloadAsync(); }
    }
    private Task NextDetectionsAsync() => detectionPage?.NextCursor is { } cursor ? NavigateDetectionsAsync(cursor, true) : Task.CompletedTask;
    private Task NavigateIocAsync(int page) => RunAsync(async token =>
    {
        var result = await Monitoring.GetIocDetectionsAsync(DeviceId, from, until, page, token) ?? throw new InvalidOperationException("Device missing");
        token.ThrowIfCancellationRequested(); iocDetections = result;
    });
    private Task PreviousDetectionsAsync() => detectionCursors.TryPeek(out var cursor) ? NavigateDetectionsAsync(cursor, false) : Task.CompletedTask;
    private Task NavigateDetectionsAsync(string? cursor, bool forward) => RunAsync(async token =>
    {
        var page = await Monitoring.GetDetectionsAsync(DeviceId, from, until, cursor, token) ?? throw new InvalidOperationException("Device missing");
        token.ThrowIfCancellationRequested(); detectionPage = page;
        if (forward) detectionCursors.Push(detectionCursor); else detectionCursors.Pop();
        detectionCursor = cursor;
    });
    private Task NextGapsAsync() => detectionGaps?.NextCursor is { } cursor ? NavigateGapsAsync(cursor, true) : Task.CompletedTask;
    private Task PreviousGapsAsync() => gapCursors.TryPeek(out var cursor) ? NavigateGapsAsync(cursor, false) : Task.CompletedTask;
    private Task NavigateGapsAsync(string? cursor, bool forward) => RunAsync(async token =>
    {
        var page = await Monitoring.GetDetectionGapsAsync(DeviceId, from, until, cursor, token) ?? throw new InvalidOperationException("Device missing");
        token.ThrowIfCancellationRequested(); detectionGaps = page;
        if (forward) gapCursors.Push(gapCursor); else gapCursors.Pop();
        gapCursor = cursor;
    });
    private async Task ChangeSourceAsync(ChangeEventArgs args)
    {
        if (!int.TryParse(args.Value?.ToString(), out var value)) return;
        selectedSource = (InventorySource)value;
        selected = sources.FirstOrDefault(x => x.Source == selectedSource);
        usePartial = true;
        await RunAsync(LoadSelectedAsync);
    }
    private async Task ChangeSnapshotAsync(ChangeEventArgs args)
    {
        usePartial = args.Value?.ToString() == "partial";
        await RunAsync(LoadSelectedAsync);
    }
    private async Task LoadSelectedAsync(CancellationToken token)
    {
        chunk = null; chunkIndex = 0;
        var partial = usePartial && selected?.PartialSnapshotId is not null;
        snapshotId = partial ? selected!.PartialSnapshotId : selected?.CurrentSnapshotId;
        snapshotAt = partial ? selected!.PartialObservedAt : selected?.CurrentObservedAt;
        if (snapshotId is { } id) await FetchChunkAsync(id, 0, token);
    }
    private Task LoadChunkAsync(int index) => snapshotId is { } id ? RunAsync(token => FetchChunkAsync(id, index, token)) : Task.CompletedTask;
    private async Task FetchChunkAsync(Guid id, int index, CancellationToken token)
    {
        var result = await Monitoring.GetInventoryChunkAsync(DeviceId, selectedSource, id, index, token);
        token.ThrowIfCancellationRequested();
        if (result is null) { chunk = null; snapshotId = null; error = "快照已更新，請重新載入最新資料。"; return; }
        chunk = result; chunkIndex = index;
    }
    private async Task ChangeMetricAsync(ChangeEventArgs args)
    {
        if (int.TryParse(args.Value?.ToString(), out int value))
        {
            metricKind = (AgentMetricKind)value;
            await RunAsync(token => LoadMetricPageAsync(0, token));
        }
    }
    private async Task LoadMetricIssuesAsync(CancellationToken token)
    {
        DateTimeOffset issueFrom = from > until.AddDays(-30) ? from : until.AddDays(-30);
        HostMetricPage? issuePage = await Monitoring.GetMetricsAsync(DeviceId, issueFrom, until, null, AgentMetricKind.CollectionUnavailable, token);
        token.ThrowIfCancellationRequested();
        metricIssues = (issuePage ?? throw new InvalidOperationException("Device missing")).Items
            .DistinctBy(x => (x.AgentId, x.Dimension)).Take(10).ToArray();
    }

    private static string MetricIssueName(string source) => source switch
    {
        AgentMetricUnavailableSource.PermissionDenied => "權限不足",
        AgentMetricUnavailableSource.Unsupported => "平台不支援",
        AgentMetricUnavailableSource.Error => "採集錯誤",
        _ => "資料未能取得，原因未知"
    };
    private async Task LoadMetricPageAsync(int pageNumber, CancellationToken token, bool refreshIssues = false)
    {
        var page = await Monitoring.GetMetricSeriesAsync(DeviceId, from, until, metricKind, pageNumber, token);
        token.ThrowIfCancellationRequested();
        metricPage = page ?? throw new InvalidOperationException("Device missing");
        var retentionHours = page.RollupRetentionDays * 24;
        if (rangeHours > retentionHours || (rangeHours is not (24 or 168 or 720 or 8760) && rangeHours != retentionHours))
        {
            var available = Math.Min(rangeHours, retentionHours);
            rangeHours = available == retentionHours ? available : available >= 8760 ? 8760 : available >= 720 ? 720 : available >= 168 ? 168 : 24;
            from = until.AddHours(-rangeHours);
            refreshIssues = true;
            pageNumber = 0;
            page = await Monitoring.GetMetricSeriesAsync(DeviceId, from, until, metricKind, pageNumber, token)
                ?? throw new InvalidOperationException("Device missing");
            token.ThrowIfCancellationRequested();
            metricPage = page;
        }
        metricPageNumber = pageNumber;
        if (refreshIssues) await LoadMetricIssuesAsync(token);
        series = page.Items;
        seriesIndex = 0; points = []; metricThreshold = null; metricIncomplete = false;
        if (restoreSelection is { } selection)
        {
            restoreSelection = null;
            while (seriesIndex < series.Count && series[seriesIndex] != selection.Series) seriesIndex++;
            if (seriesIndex == series.Count)
            {
                error = L["找不到此來源，請重新載入後選擇其他來源。"].Value;
                return;
            }
        }
        if (series.Count > 0) await LoadSeriesAsync(token);
    }
    private Task NextMetricsAsync() => metricPage?.HasMore == true ? RunAsync(token => LoadMetricPageAsync(metricPageNumber + 1, token)) : Task.CompletedTask;
    private Task PreviousMetricsAsync() => metricPageNumber > 0 ? RunAsync(token => LoadMetricPageAsync(metricPageNumber - 1, token)) : Task.CompletedTask;
    private Task RefreshMetricAsync() => RunAsync(LoadSeriesAsync);
    private async Task ChangeSeriesAsync(ChangeEventArgs args)
    {
        if (int.TryParse(args.Value?.ToString(), out var index) && index >= 0 && index < series.Count) { seriesIndex = index; await RunAsync(LoadSeriesAsync); }
    }
    private async Task LoadSeriesAsync(CancellationToken token)
    {
        var item = series[seriesIndex];
        var bucketSeconds = rangeHours <= 24 ? 300 : rangeHours <= 168 ? 3600 : rangeHours <= 720 ? 14400 : rangeHours <= 999 * 24 ? 86400 : 604800;
        var result = await Monitoring.AggregateMetricsAsync(DeviceId, item.AgentId, from, until, metricKind, item.Source, item.Dimension, bucketSeconds, token);
        token.ThrowIfCancellationRequested();
        if (result is null) throw new InvalidOperationException("Agent missing");
        var output = new List<TimeSeriesPoint>();
        DateTimeOffset? last = null;
        foreach (var bucket in result.Buckets)
        {
            if (last is { } time && bucket.Start - time > TimeSpan.FromSeconds(result.BucketSeconds)) output.Add(new(time.AddSeconds(result.BucketSeconds), null));
            output.Add(new(bucket.Start, bucket.Average)); last = bucket.Start;
        }
        var threshold = await Monitoring.GetMetricThresholdAsync(DeviceId, item.AgentId, metricKind, item.Source, item.Dimension, token);
        token.ThrowIfCancellationRequested();
        points = output;
        metricIncomplete = result.HasIncompleteBuckets;
        metricThreshold = threshold ?? throw new InvalidOperationException("Agent missing");
    }
    private string SettingsLink(string section) => Navigation.GetUriWithQueryParameters(
        Navigation.ToAbsoluteUri($"/devices/{DeviceId:D}/{section}").AbsoluteUri,
        new Dictionary<string, object?> { ["group"] = OriginGroup, ["hours"] = rangeHours, ["list"] = OriginGroup.HasValue ? null : DeviceListQuery });

    private string ThresholdEditUrl(HostMetricSeries item) =>
        new MetricSelection(item, metricKind, rangeHours, metricPageNumber).Link(Navigation, DeviceId, OriginGroup, edit: true, deviceListQuery: DeviceListQuery);
    private static string ThresholdStateName(HostMetricThresholdStatus status) => status.State switch
    {
        HostMetricThresholdState.NotConfigured => "未設定閾值",
        HostMetricThresholdState.Disabled => "閾值已停用",
        HostMetricThresholdState.Normal => "未達觸發條件",
        HostMetricThresholdState.Exceeded => "已達閾值",
        HostMetricThresholdState.Unknown => status.UnknownReason switch
        {
            HostMetricUnknownReason.NoSample => "未知：尚無樣本",
            HostMetricUnknownReason.Stale => "未知：樣本已過期",
            HostMetricUnknownReason.FutureTimestamp => "未知：樣本時間晚於平台時間",
            _ => "未知：無法判定"
        },
        _ => "未知：無法判定"
    };
    private Task NextLogsAsync() => logs?.NextCursor is { } cursor ? NavigateLogsAsync(cursor, true) : Task.CompletedTask;
    private Task PreviousLogsAsync() => logCursors.TryPeek(out var cursor) ? NavigateLogsAsync(cursor, false) : Task.CompletedTask;
    private Task NavigateLogsAsync(string? cursor, bool forward) => RunAsync(async token =>
    {
        var page = await Monitoring.GetLogsAsync(DeviceId, from, until, cursor, token);
        token.ThrowIfCancellationRequested(); logs = page ?? throw new InvalidOperationException("Device missing");
        if (forward) logCursors.Push(logCursor); else logCursors.Pop();
        logCursor = cursor;
    });
    private Task NextChangesAsync() => changes?.NextCursor is { } cursor ? NavigateChangesAsync(cursor, true) : Task.CompletedTask;
    private Task PreviousChangesAsync() => changeCursors.TryPeek(out var cursor) ? NavigateChangesAsync(cursor, false) : Task.CompletedTask;
    private Task NavigateChangesAsync(string? cursor, bool forward) => RunAsync(async token =>
    {
        var page = await Monitoring.GetIntegrityChangesAsync(DeviceId, from, until, cursor, token);
        token.ThrowIfCancellationRequested(); changes = page ?? throw new InvalidOperationException("Device missing");
        if (forward) changeCursors.Push(changeCursor); else changeCursors.Pop();
        changeCursor = cursor;
    });
    private Task OpenBaselineAsync(IntegrityScopeMonitoringView scope)
    {
        baseline = null; baselineScopeId = scope.ScopeId; baselineSnapshotId = scope.SnapshotId;
        return LoadBaselineAsync(0);
    }
    private Task LoadBaselineAsync(int index) => baselineScopeId is { } scope && baselineSnapshotId is { } snapshot
        ? RunAsync(async token =>
        {
            var result = await Monitoring.GetIntegrityChunkAsync(DeviceId, scope, snapshot, index, token);
            token.ThrowIfCancellationRequested();
            if (result is null) { baseline = null; baselineSnapshotId = null; error = L["基線已更新，請重新載入最新資料。"].Value; return; }
            baseline = result;
        }) : Task.CompletedTask;
    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        activeLoad?.Cancel();
        using var load = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeLoad = load; loading = true; error = null; unauthorized = false;
        try { await action(load.Token); }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (UnauthorizedAccessException) when (!load.IsCancellationRequested) { unauthorized = true; }
        catch (Exception ex) when (!load.IsCancellationRequested) { Logger.LogWarning("Could not load host monitoring data: {ExceptionType}", ex.GetType().Name); error = L["無法讀取此項資料，請稍後重試。"].Value; }
        catch (Exception) when (load.IsCancellationRequested) { }
        finally { if (ReferenceEquals(activeLoad, load)) { activeLoad = null; loading = false; } }
    }
    public async ValueTask DisposeAsync() { await lifetime.CancelAsync(); lifetime.Dispose(); }
    private string DisplayTime(DateTimeOffset? value) => value?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? L["尚無資料"].Value;
    private static string AgeNotice(DateTimeOffset? value) => value is null ? "" : value > DateTimeOffset.UtcNow ? "（時間異常）" : DateTimeOffset.UtcNow - value > TimeSpan.FromHours(24) ? "（超過 24 小時）" : "";
    private static string OutcomeName(InventoryOutcome? value) => value switch { InventoryOutcome.Complete => "完整", InventoryOutcome.Partial => "部分", InventoryOutcome.PermissionDenied => "權限不足", InventoryOutcome.Unsupported => "不支援", InventoryOutcome.Error => "採集失敗", _ => "尚無回報" };
    private string IntegrityItemName(IntegrityItem? item)
    {
        if (item is null) return "—";
        if (!IntegrityKey.IsValid(item.Kind, item.Key)) return item.Key;
        if (item.Key.Length == 1) return L["範圍根節點"].Value;
        string[] parts = item.Key.Split('/');
        for (int index = 1; index < parts.Length; index++)
        {
            string component = parts[index][1..];
            parts[index] = component.Length == 0 ? L["（預設值）"].Value : Uri.UnescapeDataString(component);
        }
        return string.Join(" › ", parts, 1, parts.Length - 1);
    }

    private static string IntegrityKindName(IntegrityItemKind value) => value switch
    {
        IntegrityItemKind.File => "檔案",
        IntegrityItemKind.Directory => "目錄",
        IntegrityItemKind.RegistryKey => "登錄機碼",
        IntegrityItemKind.RegistryValue => "登錄值",
        _ => "未知"
    };

    private static string IntegrityChangeName(IntegrityChangeType value) => value switch
    {
        IntegrityChangeType.Added => "新增",
        IntegrityChangeType.Modified => "修改",
        IntegrityChangeType.Removed => "移除",
        _ => "未知"
    };
    private static string IntegrityOutcomeName(IntegrityScanOutcome? value) => value switch { IntegrityScanOutcome.Complete => "完整", IntegrityScanOutcome.Partial => "部分", IntegrityScanOutcome.PermissionDenied => "權限不足", IntegrityScanOutcome.Unsupported => "不支援", IntegrityScanOutcome.Error => "掃描失敗", _ => "尚無回報" };
    private static string InventoryStatusName(InventoryCompletion? value) => value switch { InventoryCompletion.Complete => "已接受完整資料", InventoryCompletion.Partial => "部分資料", InventoryCompletion.Expired => "接收逾期", InventoryCompletion.Rejected => "已拒收", _ => "尚未完成" };
    private static string IntegrityStatusName(IntegrityCompletion? value) => value switch { IntegrityCompletion.Complete => "已接受完整資料", IntegrityCompletion.Partial => "部分資料", IntegrityCompletion.Expired => "接收逾期", IntegrityCompletion.Rejected => "已拒收", _ => "尚未完成" };
    internal static string SourceName(InventorySource source) => source switch { InventorySource.WindowsSoftware32 => "Windows 軟體（32 位元登錄檢視）", InventorySource.WindowsSoftware64 => "Windows 軟體（64 位元登錄檢視）", InventorySource.LinuxDpkg => "Debian 軟體", InventorySource.LinuxRpm => "RPM 軟體", InventorySource.LinuxAccounts => "Linux 帳號", InventorySource.WindowsAccounts => "Windows 帳號", InventorySource.LinuxGroups => "Linux 群組", InventorySource.WindowsGroups => "Windows 群組", InventorySource.WindowsQuickFix => "Windows 修補程式", InventorySource.WindowsUpdate => "Windows Update 快取觀察", InventorySource.HostSystem => "系統資訊", InventorySource.HostNetwork => "網路介面", InventorySource.HostVolumes => "磁碟空間", InventorySource.HostProcesses => "程序", InventorySource.HostServices => "作業系統服務", InventorySource.HostListeners => "監聽連線", _ => source.ToString() };
    internal static string EntryDetails(InventoryEntry entry, InventorySource source, Microsoft.Extensions.Localization.IStringLocalizer<HostText> localizer)
    {
        var fields = new List<string> { $"{localizer["識別"]}：{entry.Key}" };
        void Add(string name, object? value) { if (value is not null && !string.IsNullOrWhiteSpace(value.ToString())) fields.Add($"{localizer[name]}：{value}"); }
        Add("版本", entry.Version); Add("作業系統", entry.OperatingSystem); Add("架構", entry.Architecture);
        Add("作業系統系列", entry.OperatingSystemFamily); Add("發行版", entry.DistributionId); Add("發行版版本", entry.DistributionVersion);
        Add("Windows 安裝類型", entry.WindowsInstallationType);
        Add("程序架構", entry.ProcessArchitecture); Add("執行階段", entry.Runtime); Add("Agent 版本", entry.AgentVersion); Add("可用處理器數", entry.AvailableProcessorCount);
        Add("供應商", entry.Supplier); Add("安裝日期", entry.InstalledOn); Add(source == InventorySource.HostProcesses ? "程序 ID" : "帳號／群組 ID", entry.NumericId); Add("主要群組 ID", entry.PrimaryGroupId);
        Add("啟動時間（UTC）", entry.BootedAt?.ToUniversalTime().ToString("u")); Add("記憶體（bytes）", entry.TotalMemoryBytes);
        Add("容量（bytes）", entry.CapacityBytes); Add("位址", entry.Address); Add("連接埠", entry.Port); Add("通訊協定", entry.Protocol);
        Add("狀態", entry.ServiceStatus); Add("啟動模式", entry.StartupMode); Add("執行身分", entry.RunAs);
        Add("執行檔", entry.ExecutablePath); Add("命令列", entry.CommandLine); Add("父程序 ID", entry.ParentProcessId);
        Add("程序啟動時間（UTC）", entry.ProcessStartedAt?.ToUniversalTime().ToString("u")); Add("擁有程序 ID", entry.OwningProcessId);
        if (source == InventorySource.WindowsUpdate)
        {
            Add("更新 ID", entry.UpdateId); Add("更新修訂", entry.UpdateRevision);
            Add("已安裝", entry.UpdateInstalled is null ? null : entry.UpdateInstalled.Value ? localizer["是"].Value : localizer["否"].Value);
            Add("需要重新啟動", entry.UpdateRebootRequired is null ? null : entry.UpdateRebootRequired.Value ? localizer["是"].Value : localizer["否"].Value);
            if (entry.UpdateCves is { } cves) Add("CVE", localizer["{0} 筆{1}", cves.Count, cves.Count == 0 ? "" : "：" + string.Join("、", cves.Take(5)) + (cves.Count > 5 ? "…" : "")].Value);
            if (entry.UpdateKbs is { } kbs) Add("KB", localizer["{0} 筆{1}", kbs.Count, kbs.Count == 0 ? "" : "：" + string.Join("、", kbs.Take(5)) + (kbs.Count > 5 ? "…" : "")].Value);
        }
        return string.Join(" · ", fields);
    }
    private static string SeriesName(HostMetricSeries item) => $"{item.Source}{(item.Dimension is null ? "" : " · " + item.Dimension)} · Agent {item.AgentId:D}";

}
