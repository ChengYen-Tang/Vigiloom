using Vigiloom.Contracts.Agent;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Devices;

internal static class CpuEdition
{
    public static string Standard => T("標準版", "标准版", "Standard");
    public static string Compatibility => T("舊版 CPU 相容版", "旧版 CPU 兼容版", "Legacy CPU compatibility");
    public static string Requirements => T(
        "標準版需要 SSE3、SSSE3、SSE4.1、SSE4.2、POPCNT、CX16。舊主機或虛擬機器缺少其中一項時，請選相容版。",
        "标准版需要 SSE3、SSSE3、SSE4.1、SSE4.2、POPCNT、CX16。旧主机或虚拟机缺少其中一项时，请选兼容版。",
        "Standard requires SSE3, SSSE3, SSE4.1, SSE4.2, POPCNT and CX16. Choose compatibility if the host or VM lacks any of these.");

    public static string Label(string target) => AgentPlatform.IsCompatibility(target) ? Compatibility : Standard;

    public static string Package(string target) => $"{AgentPlatform.BaseRid(target)} · {Label(target)}";

    public static string Version(string? version, string? target) =>
        version is null ? "—" : target is null ? version : $"{version} · {Label(target)}";

    public static string Support(AgentCpuFeatures? features) => features switch
    {
        null => T("CPU 指令集尚未回報", "CPU 指令集尚未上报", "CPU features not reported"),
        AgentCpuFeatures.Standard => T("CPU 支援標準版", "CPU 支持标准版", "CPU supports Standard"),
        _ => T("需使用相容版，缺少 ", "需使用兼容版，缺少 ", "Compatibility required. Missing ") +
             (AgentCpuFeatures.Standard & ~features.Value).ToString().Replace("Sse41", "SSE4.1").Replace("Sse42", "SSE4.2").ToUpperInvariant()
    };
}
