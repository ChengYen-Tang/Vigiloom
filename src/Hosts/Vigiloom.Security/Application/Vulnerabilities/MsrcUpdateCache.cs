using Microsoft.Extensions.Caching.Memory;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Shares projected vendor data across pages. No installed KBs or host decisions are cached.</summary>
public sealed class MsrcUpdateCache : IDisposable
{
    internal sealed record Key(Guid Source, Guid Revision, string SourceVersion, string Activation, string? Product, string Cves);

    // Charge by requested CVEs, including misses. Each CVE has at most 11 remediation records.
    private readonly MemoryCache entries = new(new MemoryCacheOptions { SizeLimit = 2048 });

    internal MsrcUpdateSummary? Read(Key key) => entries.Get<MsrcUpdateSummary>(key);

    internal void Store(Key key, MsrcUpdateSummary value, int count) =>
        entries.Set(key, value, new MemoryCacheEntryOptions
        {
            Size = Math.Max(1, count),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10)
        });

    public void Dispose() => entries.Dispose();
}
