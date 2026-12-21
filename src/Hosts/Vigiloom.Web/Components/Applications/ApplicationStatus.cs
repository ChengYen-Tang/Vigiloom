using Vigiloom.Infrastructure.Clients.Overview;
using Vigiloom.Contracts.Services;
using Vigiloom.Web.ServiceDetails;
using Vigiloom.Web.Workspace;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Applications;

internal readonly record struct ApplicationStatus(ServiceHealthStatus? Health, bool CollectionStopped = false, bool SourceRevoked = false)
{
    internal ApplicationStatus(ApplicationWorkspaceData data) : this(data.Health, data.Detail.CollectionStopped, data.Detail.SourceRevoked) { }

    internal bool Inactive => WorkspaceOverviewReader.IsInactive(CollectionStopped, SourceRevoked, Health?.UnknownReasons);
    internal string Tone => Inactive ? "muted" : Color(Health?.State ?? ServiceHealthState.Unknown);
    internal string Text => (CollectionStopped, SourceRevoked, Health?.UnknownReasons) switch
    {
        (true, _, _) => T("收集已停止", "收集已停止", "Collection stopped"),
        (_, true, _) => T("來源已撤銷", "来源已撤销", "Source revoked"),
        (_, _, ServiceHealthUnknownReason.Disabled) => T("健康檢查已停用", "健康检查已停用", "Health checks disabled"),
        (_, _, ServiceHealthUnknownReason.NotConfigured) => T("尚未設定健康檢查", "尚未设置健康检查", "No health check configured"),
        _ => Label(Health?.State ?? ServiceHealthState.Unknown)
    };

    internal static string Color(ServiceHealthState state) => state switch
    {
        ServiceHealthState.Healthy => "good", ServiceHealthState.Unhealthy => "bad", ServiceHealthState.Degraded => "warn", _ => "muted"
    };
    internal static string Label(ServiceHealthState state) => state switch
    {
        ServiceHealthState.Healthy => T("正常", "正常", "Healthy"),
        ServiceHealthState.Unhealthy => T("異常", "异常", "Unhealthy"),
        ServiceHealthState.Degraded => T("警告", "警告", "Degraded"),
        _ => T("等待資料", "等待数据", "Waiting for data")
    };
}
