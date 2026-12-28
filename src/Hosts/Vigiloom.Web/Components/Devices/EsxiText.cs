using Microsoft.AspNetCore.Mvc;
using Vigiloom.Contracts.Devices;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Devices;

internal static class EsxiText
{
    public static async Task<IResult> TestAsync([FromForm] string address, [FromForm] string username,
        [FromForm] string password, IEsxiMonitoring monitoring, CancellationToken token)
    {
        EsxiLogin login = new() { Username = username.Trim(), Password = password };
        if (!login.IsValid() || string.IsNullOrWhiteSpace(address)) return Results.BadRequest();
        try
        {
            EsxiStatus status = await monitoring.TestAsync(address.Trim(), login, token);
            return Results.Ok(new { connected = status == EsxiStatus.Connected, message = Label(status) });
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    public static string Label(EsxiStatus status) => status switch
    {
        EsxiStatus.Pending => T("等待採集", "等待采集", "Pending"),
        EsxiStatus.Connected => T("已連線", "已连接", "Connected"),
        EsxiStatus.Partial => T("部分資料無法取得", "部分数据无法获取", "Partial collection"),
        EsxiStatus.InvalidCredentials => T("帳號或密碼錯誤", "账号或密码错误", "Invalid credentials"),
        EsxiStatus.CredentialError => T("請重新設定帳密", "请重新设置账号密码", "Re-enter credentials"),
        EsxiStatus.AccessDenied => T("權限不足", "权限不足", "Access denied"),
        EsxiStatus.NotStandalone => T("請指定 ESXi 主機", "请指定 ESXi 主机", "Use an ESXi host address"),
        EsxiStatus.CertificateError => T("憑證驗證失敗", "证书验证失败", "Certificate validation failed"),
        EsxiStatus.InvalidResponse => T("回應格式異常", "响应格式异常", "Invalid response"),
        EsxiStatus.Timeout => T("連線逾時", "连接超时", "Connection timed out"),
        _ => T("無法連線", "无法连接", "Connection failed")
    };
}
