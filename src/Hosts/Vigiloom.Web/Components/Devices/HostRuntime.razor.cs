using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Web.Components.Layout;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Devices;

public partial class HostRuntime
{
    [Parameter] public Guid Id { get; set; }
    [Parameter] public Guid? Group { get; set; }
    [CascadingParameter] private HttpContext HttpContext { get; set; } = default!;
    private static readonly InventorySource[] Sources = [InventorySource.HostProcesses, InventorySource.HostServices, InventorySource.HostListeners];
    private RuntimePage? data;
    private InventorySource source;
    private string? search, protocol, state, sort;
    private Guid? agentId;
    private int? port;
    private int page;
    private bool failed, invalid;
    private bool Filtered => search != null || state != null || protocol != null || port.HasValue;
    private string DevicePath => $"/devices/{Id:D}";
    private static string StateLabel => T("狀態", "状态", "State");
    private string SearchLabel => source switch
    {
        InventorySource.HostServices => T("搜尋服務名稱", "搜索服务名称", "Search service name"),
        InventorySource.HostListeners => T("程序、PID 或位址", "进程、PID 或地址", "Process, PID or address"),
        _ => T("程序名稱或 PID", "进程名称或 PID", "Process name or PID")
    };

    protected override async Task OnParametersSetAsync()
    {
        CancellationToken token = HttpContext.RequestAborted;
        IQueryCollection query = HttpContext.Request.Query;
        if (!Enum.TryParse(query["source"], out source) || !Sources.Contains(source)) source = InventorySource.HostProcesses;
        sort = query["sort"].FirstOrDefault();
        if (!RuntimePage.AcceptsSort(source, sort)) sort = null;
        bool listeners = source == InventorySource.HostListeners;
        search = query["search"].ToString().Trim() is { Length: > 0 } term ? term : null;
        state = source == InventorySource.HostServices ? query["state"].ToString() switch
        { "running" or "stopped" or "failed" or "other" => query["state"].ToString(), _ => null } : null;
        protocol = listeners && query["protocol"].ToString() is "tcp" or "udp" ? query["protocol"].ToString() : null;
        port = listeners && int.TryParse(query["port"], out int value) && value is >= 1 and <= 65535 ? value : null;
        page = int.TryParse(query["sectionPage"], out int number) && number is >= 1 and <= InventoryChunkCodec.MaximumSnapshotItems / RuntimePage.PageSize ? number : 1;
        data = null;
        failed = false;
        invalid = search?.Length > 200 || listeners && !string.IsNullOrEmpty(query["port"]) && port == null;
        if (invalid) return;
        try
        {
            DeviceInventoryView? inventory = await Host.GetInventoryAsync(Id, token);
            agentId = inventory?.AgentId;
            if (agentId is Guid agent)
                data = await Inventory.GetRuntimeAsync(Id, agent, source, search, state, protocol, port, page, token, sort);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Logger.LogWarning(error, "Could not load runtime snapshot for {Device}", Id);
            failed = true;
        }
    }

    private string Link(InventorySource target, int? number = null, string? order = null) => InventoryContext.Read(HttpContext.Request.Query).Detail(
        QueryHelpers.AddQueryString(DevicePath, new Dictionary<string, string?>
        {
            ["tab"] = "processes", ["group"] = Group?.ToString("D"), ["source"] = target.ToString(), ["sectionPage"] = number?.ToString(),
            ["sort"] = order ?? (target == source ? sort : null),
            ["search"] = number.HasValue ? search : null, ["state"] = number.HasValue ? state : null,
            ["protocol"] = number.HasValue ? protocol : null, ["port"] = number.HasValue ? port?.ToString() : null
        }));
    private static string ServiceTone(string? state) => state?.ToUpperInvariant() switch
    { "RUNNING" or "ACTIVE" => "good", "STOPPED" or "INACTIVE" => "warn", "FAILED" => "bad", _ => "neutral" };
    private static string ServiceState(string? state) => state?.ToUpperInvariant() switch
    {
        "RUNNING" or "ACTIVE" => T("執行中", "运行中", "Running"),
        "STOPPED" or "INACTIVE" => T("已停止", "已停止", "Stopped"),
        "FAILED" => T("失敗", "失败", "Failed"),
        _ => state ?? "—"
    };
    private static string Title(InventorySource source) => source switch
    {
        InventorySource.HostProcesses => T("程序快照", "进程快照", "Process snapshot"),
        InventorySource.HostServices => T("OS 服務", "OS 服务", "OS services"),
        _ => T("監聽埠", "监听端口", "Listening ports")
    };

    private string SortLink(string order) => Link(source, 1, order);

    private string DetailKey(RuntimeRow row) =>
        $"runtime-{Id:N}-{agentId:N}-{row.Pid}-{row.StartedAt?.UtcTicks}-{row.Protocol}-{row.Address}-{row.Port}";

    private static string Account(RuntimeRow row) => row.AccountName ?? row.RunAs ?? "—";

    private static string Memory(long? bytes) => bytes switch
    {
        null => "—",
        >= 1L << 30 => $"{bytes / 1073741824d:N2} GiB",
        >= 1L << 20 => $"{bytes / 1048576d:N1} MiB",
        >= 1024 => $"{bytes / 1024d:N1} KiB",
        _ => $"{bytes} B"
    };

    private static string ProcessLabel => T("程序名稱", "进程名称", "Process name");
    private static string AccountLabel => T("執行帳號", "执行账号", "Account");
    private static string PortLabel => T("連接埠", "端口", "Port");
    private static string AddressLabel => T("本機位址", "本地地址", "Local address");
    private static string ProtocolLabel => T("協定", "协议", "Protocol");
    private static string StartedLabel => T("啟動時間", "启动时间", "Started");
    private static string MemoryLabel => T("記憶體", "内存", "Memory");
    private static string StartupLabel => T("啟動類型", "启动类型", "Startup type");
    private static string ServiceLabel => T("服務", "服务", "Service");

    private (string Key, string Label)[] Columns => source switch
    {
        InventorySource.HostServices => [("name", ServiceLabel), ("state", StateLabel), ("startup", StartupLabel)],
        InventorySource.HostListeners => [("port", PortLabel), ("protocol", ProtocolLabel), ("address", AddressLabel),
            ("name", ProcessLabel), ("pid", "PID"), ("account", AccountLabel)],
        _ => [("name", ProcessLabel), ("pid", "PID"), ("account", AccountLabel), ("cpu", "CPU"),
            ("memory", MemoryLabel), ("started", StartedLabel)]
    };
}
