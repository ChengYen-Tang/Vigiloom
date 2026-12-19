using Microsoft.AspNetCore.Components;
using Vigiloom.Web.Components.Devices;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Management;

public partial class SettingsDirectory
{
    [Parameter] public string? Search { get; set; }
    private Category[] Matches = [];

    protected override void OnParametersSet()
    {
        string[] terms = Search?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        Matches = terms.Length == 0 ? Sections : Sections
            .Select(category => category with { Links = Find(category, terms).ToArray() })
            .Where(category => category.Links.Length > 0).ToArray();
    }

    private static IEnumerable<(string Label, string Path)> Find(Category category, string[] terms)
    {
        bool MatchesAll(string text) => terms.All(term => text.Contains(term, StringComparison.CurrentCultureIgnoreCase));
        foreach ((string label, string path) in category.Links)
        {
            if (MatchesAll(category.Heading))
            {
                yield return (label, path);
                continue;
            }

            bool found = false;
            foreach ((string child, string destination, string keywords) in Subsections(path))
            {
                if (!MatchesAll($"{category.Heading} {child} {keywords}")) continue;
                yield return (child, destination);
                found = true;
            }
            if (!found && MatchesAll($"{category.Heading} {label}")) yield return (label, path);
        }
    }

    private static IEnumerable<(string Label, string Path, string Keywords)> Subsections(string path)
    {
        switch (path)
        {
            case "/settings/agents":
                foreach ((string key, string label) in AgentSettingsPage.Sections)
                {
                    string keywords = key switch
                    {
                        "features" => string.Join(" ", AgentSettingsPage.FeatureNames),
                        "metrics" => "CPU I/O " + T("記憶體", "内存", "memory"),
                        _ => ""
                    };
                    yield return ($"Agent · {label}", $"{path}?section={key}", keywords);
                }
                break;
            case "/settings/ping":
            case "/settings/speed":
                string name = path == "/settings/ping" ? "Ping" : T("測速", "测速", "Speed test");
                yield return ($"{name} · {ScheduleDialog.ScheduleLabel}", path, T("間隔 逾時", "间隔 超时", "interval timeout"));
                yield return ($"{name} · {ScheduleDialog.RetentionLabel}", $"{path}/retention", T("天數", "天数", "days"));
                break;
            case "/settings/telemetry-retention":
                foreach ((string label, string destination) in ObservabilityDialog.Tabs)
                {
                    string keywords = destination switch
                    {
                        "/settings/stability" => "CPU " + T("應用穩定性條件 記憶體 延遲 錯誤率 暫存", "应用稳定性条件 内存 延迟 错误率 暂存", "application stability memory latency error rate buffer"),
                        "/settings/telemetry-retention" => T("保存天數 指標 健康歷史", "保留天数 指标 健康历史", "days metrics health history"),
                        _ => T("突發上限", "突发上限", "burst limit")
                    };
                    yield return ($"{ObservabilityDialog.Title} · {label}", destination, keywords);
                }
                break;
            case "/account/api-credentials":
                yield return (T("API 憑證", "API 凭证", "API credentials"), path, "");
                yield return (T("OTLP 憑證", "OTLP 凭证", "OTLP credentials"), $"{path}?otlp=true", "");
                break;
        }
    }

    private string PanelLink(string path) => path switch
    {
        "/account/change-password" => Account.AccountNavigation.WithReturnUrl(path, SettingsDialog.Home(Search)),
        "/security" => path,
        "/devices/archived" => Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(path, "settingsSearch", Search ?? ""),
        _ => SettingsDialog.Link(path, Search)
    };

    internal static string Title => T("平台管理", "平台管理", "Platform settings");
    private sealed record Category(string Icon, string Heading, (string Label, string Path)[] Links);
    private static Category[] Sections =>
    [
        new("/devices", T("監控設定", "监控设置", "Monitoring"), [
            (ScheduleDialog.PingTitle, "/settings/ping"),
            (ScheduleDialog.SpeedTitle, "/settings/speed"),
            (ObservabilityDialog.Title, "/settings/telemetry-retention"),
            (T("Agent 全域設定", "Agent 全局设置", "Agent settings"), "/settings/agents")]),
        new("/security", T("事件與安全", "事件与安全", "Events and security"), [
            (T("告警與 LINE 通知", "告警与 LINE 通知", "Alerts and LINE notifications"), "/settings/line"),
            (T("安全監控", "安全监控", "Security monitoring"), "/security"),
            (T("規則與情報來源", "规则与情报来源", "Rules and sources"), "/settings/intelligence"),
            (T("平台健康與排程", "平台健康与调度", "Platform health and jobs"), "/settings/jobs"),
            (T("操作稽核", "操作审计", "Audit log"), "/settings/audit")]),
        new("/services", T("資源與對外展示", "资源与对外展示", "Resources and publication"), [
            (T("群組與成員", "群组与成员", "Groups and members"), "/groups"),
            (T("公開範本與預覽", "公开模板与预览", "Public templates and preview"), "/settings/publication"),
            (DeviceList.ArchiveTitle, "/devices/archived")]),
        new("account", T("帳號與接入", "账号与接入", "Accounts and access"), [
            (T("使用者與角色", "用户与角色", "Users and roles"), "/account/manage"),
            (T("API 與 OTLP 憑證", "API 与 OTLP 凭证", "API and OTLP credentials"), "/account/api-credentials"),
            (T("Collector 與來源", "Collector 与来源", "Collector and sources"), "/settings/collector"),
            (T("修改密碼", "修改密码", "Change password"), "/account/change-password")])
    ];
}
