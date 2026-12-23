using Vigiloom.Infrastructure.Clients.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Web.AgentVersions;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Devices;

public partial class ScanSetup
{
    [Parameter, EditorRequired] public Guid Device { get; set; }
    [Parameter, EditorRequired] public Guid Actor { get; set; }
    [Parameter, EditorRequired] public string ListUrl { get; set; } = "";
    [Parameter, EditorRequired] public string Mode { get; set; } = "";
    [Parameter] public Guid? Group { get; set; }
    [SupplyParameterFromQuery] private Guid? Edit { get; set; }
    [CascadingParameter] private HttpContext Http { get; set; } = default!;

    private static readonly string[] Examples = ["Linux_Ransomware_Akira", "Windows_Ransomware_Akira"];
    private static string SourceUrl(string file) => $"https://raw.githubusercontent.com/elastic/protections-artifacts/main/yara/rules/{file}.yar";
    private string ScopeUrl => HostDialog.WithGroup(Http.Request.Query, $"/devices/{Device:D}/integrity-scopes", Group);
    private string SetupUrl(string mode) => QueryHelpers.AddQueryString(ListUrl, new Dictionary<string, string?> { ["create"] = "true", ["mode"] = mode });
    private string Library => SetupUrl("rules");
    private YaraRule[] rules = [];
    private YaraScope[] scopes = [];
    private string? error;
    private string name = "", source = "", body = "", version = "", path = "";
    private Guid? chosen;
    private bool directory;

    protected override Task OnParametersSetAsync() => RunAsync(async token =>
    {
        rules = await Scans.RulesAsync(token) ?? [];
        if (Mode == "rules")
        {
            if (Edit is Guid id && await Scans.RuleAsync(id, token) is YaraRule rule)
                (name, source, body, version) = (rule.Name, rule.Source ?? "", rule.Rules ?? "", rule.Version);
            return;
        }
        scopes = await Scans.ScopesAsync(Device, token) ?? [];
        if (scopes.FirstOrDefault(x => x.RuleId.HasValue) is YaraScope first)
            (chosen, path, directory) = (first.RuleId, first.Root, true);
    });

    private Task EditAsync() => RunAsync(async token =>
    {
        IFormCollection form = await Http.Request.ReadFormAsync(token);
        string action = form["action"].ToString();
        version = form["version"].ToString();
        name = form["name"].ToString().Trim();
        source = form["source"].ToString().Trim();
        body = form["rules"].ToString();
        if (Edit is null && Examples.Contains(action))
        {
            name = action.Replace('_', ' ');
            source = SourceUrl(action);
            action = "preview";
        }
        if (action == "preview")
        {
            body = await Scans.PreviewAsync(source, token);
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(source);
            return;
        }
        if (action == "delete" && Edit is Guid id)
        {
            if (await Scans.DeleteAsync(id, version, token)) Navigation.NavigateTo(Library, forceLoad: true);
            else error = T("規則集仍在使用中或已變更。", "规则集仍在使用中或已变更。", "Rule set is in use or has changed.");
            return;
        }
        if (action != "save" || source.Length > 0 && !YaraScanAccess.PublicRule(source)) throw new ArgumentException();
        if (await Scans.SaveAsync(new(name, body, source, Actor, Edit, version), token))
            Navigation.NavigateTo(SetupUrl("quick"), forceLoad: true);
        else error = T("名稱重複或規則已變更。", "名称重复或规则已变更。", "Duplicate name or rule set changed.");
    });

    private Task BindAsync(YaraScope scope) => RunAsync(async token =>
    {
        IFormCollection form = await Http.Request.ReadFormAsync(token);
        string value = form["rule"].ToString();
        Guid? id = value.Length == 0 ? null : Guid.Parse(value);
        if (await Scans.BindAsync(Device, new(scope.Id, form["version"].ToString(), id, Actor), token))
            Navigation.NavigateTo(SetupUrl("auto"), forceLoad: true);
        else error = T("設定已變更，請重新整理。", "设置已变更，请刷新。", "Settings changed. Refresh and try again.");
    });

    private Task QuickAsync() => RunAsync(async token =>
    {
        IFormCollection form = await Http.Request.ReadFormAsync(token);
        path = form["path"].ToString().Trim();
        chosen = Guid.Parse(form["rule"].ToString());
        directory = form.ContainsKey("directory");
        if (await Scans.QuickAsync(Device, chosen.Value, path, directory, Actor, token) is YaraScanJob job)
            Navigation.NavigateTo(QueryHelpers.AddQueryString(ListUrl, "scan", job.Id.ToString("D")), forceLoad: true);
        else error = T("請確認 Agent 與規則集仍可使用。", "请确认 Agent 与规则集仍可使用。", "Check the Agent and rule set.");
    });

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        try { await action(Http.RequestAborted); }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            error = T("請檢查路徑和規則。使用單一 .yar 或 .yara 檔，不支援 include。", "请检查路径和规则。使用单个 .yar 或 .yara 文件，不支持 include。", "Check the path and rules. Use a standalone .yar or .yara file without includes.");
        }
        catch (Exception ex) when (!Http.RequestAborted.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            Logger.LogWarning(ex, "YARA operation failed for {Device}.", Device);
            error = T("操作失敗，請確認服務或公開來源可用。", "操作失败，请确认服务或公开来源可用。", "Operation failed. Check service or public source availability.");
        }
    }
}
