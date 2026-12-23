using System.Globalization;
using Microsoft.AspNetCore.Components;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Web.Client.AgentPackages;

public partial class AgentFleet
{
    [Parameter] public bool History { get; set; }
    [Parameter] public string? InitialVersion { get; set; }
    private readonly CancellationTokenSource lifetime = new();
    private readonly Stack<int> back = [];
    private readonly Dictionary<Guid, FleetRow> selected = [];
    private readonly HashSet<Guid> conflicts = [];
    private FleetPage? page;
    private int offset, preview, ready;
    private bool busy, confirming;
    private string? search, version, platform, target, error, message;
    private Guid? group;
    private AgentConnectionState? connection;
    private DateTimeOffset updated;
    private Plan[] plan = [];
    private static readonly AgentConnectionState[] States = [AgentConnectionState.Online, AgentConnectionState.Offline,
        AgentConnectionState.AwaitingFirstHeartbeat, AgentConnectionState.ClockUncertain];

    protected override async Task OnInitializedAsync()
    {
        await Reload();
        if (page?.Packages.Any(p => p.Version == InitialVersion) == true) target = InitialVersion;
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender) _ = RefreshLoop(lifetime.Token);
    }

    private async Task RefreshLoop(CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (busy || confirming) continue;
                await Reload();
                if (!token.IsCancellationRequested) StateHasChanged();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private FleetQuery Query(int start) => new(History, start, group, search?.Trim(),
        string.IsNullOrEmpty(platform) ? null : platform, string.IsNullOrWhiteSpace(version) ? null : version.Trim(), connection);

    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (busy) return;
        busy = true;
        error = null;
        try { await action(lifetime.Token); }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!confirming) message = null;
            error = T("無法取得最新結果，請重新整理後確認。", "无法获取最新结果，请刷新后确认。", "Results unavailable. Refresh to verify.");
        }
        finally { busy = false; }
    }

    private Task Reload() => Run(token => Load(offset, token));
    private async Task Load(int start, CancellationToken token)
    {
        page = await Client.ReadAsync(Query(start), token);
        offset = start;
        updated = DateTimeOffset.UtcNow;
    }

    private Task Filter()
    {
        Clear();
        back.Clear();
        offset = 0;
        page = page is null ? null : page with { Rows = [], NextOffset = null };
        return Reload();
    }

    private Task NextPage() => Run(async token =>
    {
        if (page?.NextOffset is not int next) return;
        int previous = offset;
        await Load(next, token);
        back.Push(previous);
    });

    private Task PrevPage() => Run(async token =>
    {
        await Load(back.Peek(), token);
        back.Pop();
    });

    private void Clear()
    {
        selected.Clear();
        conflicts.Clear();
        message = null;
    }

    private void Select(FleetRow row, bool check)
    {
        if (check) selected[row.AgentId] = row;
        else selected.Remove(row.AgentId);
        conflicts.Remove(row.AgentId);
    }

    private void SelectPage(ChangeEventArgs e)
    {
        foreach (FleetRow row in page!.Rows) Select(row, e.Value is true);
    }

    private Task SelectAll() => Run(async token =>
    {
        message = T("正在選取主機…", "正在选择主机…", "Selecting hosts…");
        Dictionary<Guid, FleetRow> matches = [];
        int? next = 0;
        do
        {
            FleetPage part = await Client.ReadAsync(Query(next.Value) with { Selection = true }, token);
            foreach (FleetRow row in part.Rows) matches[row.AgentId] = row;
            next = part.NextOffset;
        } while (next.HasValue);
        Clear();
        foreach (FleetRow row in matches.Values) Select(row, true);
    });

    private sealed record Plan(FleetRow Row, FleetPackage? Package, string? Reason);
    private void Preview()
    {
        FleetPackage[] packages = page!.Packages.Where(p => p.Version == target).ToArray();
        plan = selected.Values.Select(row =>
        {
            if (row.Runtime?.Version == target)
                return new Plan(row, null, T("已是此版本", "已是此版本", "Already installed"));
            if (row.Target == target && !FleetRow.CanRetry(row.Receipt))
                return new Plan(row, null, T("已指派此版本", "已指派此版本", "Already assigned"));
            if (row.Runtime?.Platform is not string rid)
                return new Plan(row, null, T("尚未回報架構", "尚未上报架构", "Platform unknown"));
            FleetPackage? match = packages.FirstOrDefault(p => p.RuntimeIdentifier == rid && AgentPlatform.CanAssign(rid, row.Runtime.Cpu, rid))
                ?? packages.FirstOrDefault(p => AgentPlatform.CanAssign(rid, row.Runtime.Cpu, p.RuntimeIdentifier));
            return match is null
                ? new Plan(row, null, T("無相容套件", "无兼容软件包", "No compatible package"))
                : new Plan(row, match, null);
        }).OrderBy(x => x.Package is not null).ToArray();
        ready = plan.Count(x => x.Package is not null);
        preview = 0;
        confirming = true;
        message = null;
    }

    private void Cancel()
    {
        confirming = false;
        plan = [];
    }

    private Task Submit() => Run(async token =>
    {
        conflicts.Clear();
        int saved = 0;
        try
        {
            foreach (Plan[] batch in plan.Where(x => x.Package is not null).Chunk(25))
            {
                FleetChange[] changes = batch.Select(x => new FleetChange(x.Row.AgentId, x.Package!.Id, x.Row.Revision)).ToArray();
                foreach (FleetOutcome result in await Client.AssignAsync(changes, token))
                {
                    if (result.Result == VersionAssignmentResult.Saved) saved++;
                    else conflicts.Add(result.AgentId);
                }
                message = T($"已指派 {saved} 台，未指派 {conflicts.Count} 台", $"已指派 {saved} 台，未指派 {conflicts.Count} 台",
                    $"{saved} assigned, {conflicts.Count} not assigned");
                StateHasChanged();
            }
        }
        finally
        {
            selected.Clear();
            Cancel();
        }
        await Load(offset, token);
    });

    private static string T(string traditional, string simplified, string english) => CultureInfo.CurrentUICulture.Name switch
    {
        "zh-TW" => traditional, "zh-Hans" => simplified, _ => english
    };
    private static string Host => T("主機", "主机", "Host");
    private static string Connection => T("連線狀態", "连接状态", "Connection");
    private static string Version => T("目前版本", "当前版本", "Current version");
    private static string All => T("全部", "全部", "All");
    private static string Next => T("下一頁", "下一页", "Next");
    private static string Previous => T("上一頁", "上一页", "Previous");
    private static string? Time(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static string State(AgentConnectionState state) => state switch
    {
        AgentConnectionState.Online => T("連線中", "在线", "Online"),
        AgentConnectionState.Offline => T("離線", "离线", "Offline"),
        AgentConnectionState.ClockUncertain => T("時間異常", "时间异常", "Clock uncertain"),
        _ => T("等待心跳", "等待心跳", "Awaiting heartbeat")
    };

    private string Tone(FleetRow row) => conflicts.Contains(row.AgentId) ? "bad" : row.Receipt?.Result switch
    {
        AgentUpdateResultKind.Succeeded => "good",
        AgentUpdateResultKind.Failed or AgentUpdateResultKind.RollbackFailed => "bad",
        _ => ""
    };

    private string Result(FleetRow row) => conflicts.Contains(row.AgentId)
        ? T("未指派，請重新確認", "未指派，请重新确认", "Not assigned. Review again.")
        : row.Receipt?.Result switch
        {
            AgentUpdateResultKind.Succeeded => T("更新成功", "更新成功", "Updated"),
            AgentUpdateResultKind.RolledBack => T("已回滾", "已回滚", "Rolled back"),
            AgentUpdateResultKind.RollbackFailed => T("回滾失敗", "回滚失败", "Rollback failed"),
            AgentUpdateResultKind.Failed => T("更新失敗", "更新失败", "Failed"),
            _ when !row.Current => T("已取消或取代", "已取消或替换", "Cancelled or replaced"),
            AgentUpdateResultKind.Prepared => T("準備完成", "准备完成", "Prepared"),
            AgentUpdateResultKind.Stopping => T("正在停止", "正在停止", "Stopping"),
            AgentUpdateResultKind.Switching => T("正在切換", "正在切换", "Switching"),
            AgentUpdateResultKind.Starting => T("正在啟動", "正在启动", "Starting"),
            AgentUpdateResultKind.Verifying => T("正在驗證", "正在验证", "Verifying"),
            AgentUpdateResultKind.RollingBack => T("正在回滾", "正在回滚", "Rolling back"),
            _ when row.Target is null => "—",
            _ when row.Runtime?.Version == row.Target => T("已回報此版本", "已上报此版本", "Version reported"),
            _ => T("等待回報", "等待上报", "Awaiting report")
        };
}
