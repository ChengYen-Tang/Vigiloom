using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Web.Components.Pages;

public partial class Notifications
{
    [CascadingParameter] private HttpContext HttpContext { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "source")] public string? Source { get; set; }
    [SupplyParameterFromQuery(Name = "from")] public string? From { get; set; }
    [SupplyParameterFromQuery(Name = "to")] public string? To { get; set; }
    [SupplyParameterFromQuery(Name = "page")] public string? Page { get; set; }
    [SupplyParameterFromQuery(Name = "alertPage")] public string? AlertPage { get; set; }
    private NotificationPage? result;
    private AlertEpisodePage? episodes;
    private string? error;

    protected override async Task OnParametersSetAsync()
    {
        result = null;
        episodes = null;
        error = null;
        if (!string.IsNullOrEmpty(Source) && Source is not ("ping" or "service-health" or "sigma" or "ioc" or "vulnerability"))
        { error = L["請選擇有效的通知來源。"].Value; return; }
        if (!TryDate(From, out var from) || !TryDate(To, out var to))
        { error = L["請選擇有效的日期。"].Value; return; }
        if (from > to) { error = L["開始日期不能晚於結束日期。"].Value; return; }
        var page = 1;
        if (Page is not null && (!int.TryParse(Page, NumberStyles.None, CultureInfo.InvariantCulture, out page) || page is < 1 or > 1000))
        { error = L["頁碼無效，請重新查詢。"].Value; return; }
        var alertPage = 1;
        if (AlertPage is not null && (!int.TryParse(AlertPage, NumberStyles.None, CultureInfo.InvariantCulture, out alertPage) || alertPage is < 1 or > 1000))
        { error = L["頁碼無效，請重新查詢。"].Value; return; }
        try
        {
            result = await Reader.GetRecentAsync(new NotificationQuery(page, Source, from, to), HttpContext.RequestAborted);
            if (Source is null or "" or "ping" or "service-health")
                episodes = await Reader.GetEpisodesAsync(new NotificationQuery(alertPage, Source, from, to), HttpContext.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning("Notification query failed: {ExceptionType}", ex.GetType().Name);
            error = L["無法載入通知紀錄，請稍後再試。"].Value;
        }
    }

    private static bool TryDate(string? value, out DateOnly? date)
    {
        date = null;
        if (string.IsNullOrEmpty(value)) return true;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return false;
        date = parsed;
        return true;
    }

    private static string SourceLabel(string source) => source switch
    {
        "ping" => "Ping", "service-health" => "服務健康", "sigma" => "行為規則", "ioc" => "IOC 比對", "vulnerability" => "漏洞評估", _ => source
    };

    private static string EpisodeState(AlertEpisode episode) => episode.Source == "service-health" && episode.State == -1 ? "已移除" : episode.RecoveredAt is not null ? "已恢復" : episode.Source switch
    {
        "ping" => "不可達",
        "service-health" when episode.State == (int)ServiceHealthState.Degraded => "降級",
        "service-health" when episode.State == (int)ServiceHealthState.Unhealthy => "異常",
        _ => "未知"
    };

    private string? ResourceLink(NotificationView entry) => entry.ResourceId is not { } id ? null : entry.Source switch
    {
        "service-health" => WithNotificationOrigin($"/services/{id:D}"),
        "ping" or "sigma" or "ioc" or "vulnerability" => WithNotificationOrigin($"/devices/{id:D}"),
        _ => null
    };

    private string DeliveryHistoryUrl => QueryHelpers.AddQueryString("/settings/line", "notificationQuery", FilterQuery(Page, AlertPage)) + "#recent-deliveries";
    private string WithNotificationOrigin(string path) => QueryHelpers.AddQueryString(path, "list", "/notifications" + HttpContext.Request.QueryString);
    private string PageUrl(int page) => "/notifications" + FilterQuery(page.ToString(CultureInfo.InvariantCulture), AlertPage);
    private string AlertPageUrl(int page) => "/notifications" + FilterQuery(Page, page.ToString(CultureInfo.InvariantCulture));
    private string FilterQuery(string? page, string? alertPage) => QueryHelpers.AddQueryString("", new Dictionary<string, string?>
    {
        ["source"] = Source, ["from"] = From, ["to"] = To, ["page"] = page, ["alertPage"] = alertPage
    });
}
