using System.Runtime.Intrinsics.X86;

namespace Vigiloom.Contracts.Agent;

// CPUID leaf 1, ECX. Only report the extra instructions required by the standard build.
[Flags]
public enum AgentCpuFeatures
{
    None = 0,
    Sse3 = 1 << 0,
    Ssse3 = 1 << 9,
    Cx16 = 1 << 13,
    Sse41 = 1 << 19,
    Sse42 = 1 << 20,
    Popcnt = 1 << 23,
    Standard = Sse3 | Ssse3 | Cx16 | Sse41 | Sse42 | Popcnt
}

public static class AgentPlatform
{
    // The wire and package key includes the CPU edition. Only the base RID goes to dotnet publish.
    public const string CompatibilitySuffix = "-compat";

    public static bool IsCompatibility(string target) => target.EndsWith(CompatibilitySuffix, StringComparison.Ordinal);

    public static string BaseRid(string target) => IsCompatibility(target) ? target[..^CompatibilitySuffix.Length] : target;

    public static bool IsValid(string? target) => target is not null && BaseRid(target) is "win-x64" or "win-x86" or "linux-x64";

    public static AgentCpuFeatures Detect() => X86Base.IsSupported
        ? (AgentCpuFeatures)X86Base.CpuId(1, 0).Ecx & AgentCpuFeatures.Standard
        : AgentCpuFeatures.None;

    public static bool CanRun(string platform, AgentCpuFeatures features, string target) =>
        IsValid(target) && BaseRid(platform) == BaseRid(target) &&
        (IsCompatibility(target) || (features & AgentCpuFeatures.Standard) == AgentCpuFeatures.Standard);

    public static bool CanAssign(string? reported, AgentCpuFeatures? features, string target)
    {
        if (reported is null) return IsValid(target) && !IsCompatibility(target);
        // Older clients only understand their original, unsuffixed target.
        if (features is null) return IsValid(target) && reported == target;
        return CanRun(reported, features.Value, target);
    }
}
