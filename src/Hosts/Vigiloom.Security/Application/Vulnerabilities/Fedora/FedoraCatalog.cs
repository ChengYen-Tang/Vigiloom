using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security.Application.Vulnerabilities.Fedora;

internal sealed record FedoraTarget(int Release, string Arch)
{
    internal string Key => $"fedora-{Release}-{Arch}";

    internal static FedoraTarget? From(InventoryEntry host)
    {
        if (host is not { OperatingSystemFamily: "Linux", DistributionId: "fedora", DistributionVersion: { } version } ||
            !int.TryParse(version, out int release) || release is < 10 or > 99 || version != release.ToString()) return null;
        return host.Architecture switch
        {
            "X64" or "x64" or "x86_64" => new(release, "x86_64"),
            "Arm64" or "arm64" or "aarch64" => new(release, "aarch64"),
            _ => null
        };
    }
}

internal sealed record FedoraFix(string Package, string Arch, RpmVersion Version);
internal sealed record FedoraAdvisory(string Id, string Severity, string[] References, FedoraFix[] Fixes,
    string? Title = null, string? Description = null);
internal sealed record FedoraCatalog(string Key, bool Archived, FedoraAdvisory[] Advisories)
{
    internal ILookup<(string, string), (string Id, RpmVersion Fix)> Index() =>
        Advisories.SelectMany(a => a.Fixes.Select(f => (a.Id, f))).ToLookup(x => (x.f.Package, x.f.Arch), x => (x.Id, x.f.Version));
}

internal static partial class FedoraReader
{
    [GeneratedRegex(@"\bCVE-\d{4}-\d{4,19}\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Cve();

    [GeneratedRegex(@"^FEDORA-[0-9]{4}-[a-zA-Z0-9]{1,32}$")]
    private static partial Regex Identifier();

    internal static FedoraCatalog Read(Stream content, FedoraTarget target, bool archived, int maximumRecords, CancellationToken token)
    {
        using XmlReader reader = XmlReader.Create(content, new()
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024 * 1024
        });
        reader.MoveToContent();
        if (reader.Name != "updates") throw new InvalidDataException();
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<FedoraAdvisory> advisories = [];
        int count = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || reader.Name != "update" ||
                reader.GetAttribute("type") != "security" || reader.GetAttribute("status") != "stable") continue;
            using XmlReader subtree = reader.ReadSubtree();
            XElement entry = XElement.Load(subtree);
            string id = entry.Element("id")?.Value ?? "";
            if (!Identifier().IsMatch(id) || !seen.Add(id) || entry.Element("release")?.Value != $"Fedora {target.Release}")
                throw new InvalidDataException("Invalid Fedora security advisory identity or release.");
            HashSet<FedoraFix> fixes = [];
            foreach (XElement item in entry.Elements("pkglist").Elements("collection").Elements("package"))
            {
                string? arch = (string?)item.Attribute("arch");
                if (arch != target.Arch && arch != "noarch" && !(target.Arch == "x86_64" && arch == "i686")) continue;
                string? name = (string?)item.Attribute("name");
                string evr = $"{(string?)item.Attribute("epoch") ?? "0"}:{(string?)item.Attribute("version")}-{(string?)item.Attribute("release")}";
                if (name is not { Length: > 0 and <= 256 } || RpmVersion.Parse(evr) is not { } version || ++count > maximumRecords)
                    throw new InvalidDataException("Invalid or oversized Fedora package list.");
                fixes.Add(new(name, arch, version));
            }
            if (fixes.Count == 0) continue;
            // Prose and Bugzilla titles are search hints only. Neither establishes applicability to every binary.
            IEnumerable<string?> hints = entry.Elements("references").Elements("reference")
                .SelectMany(x => new[] { (string?)x.Attribute("id"), (string?)x.Attribute("title") })
                .Append(entry.Element("description")?.Value);
            string[] references = hints.SelectMany(s => Cve().Matches(s ?? "").Select(m => m.Value.ToUpperInvariant()))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            advisories.Add(new(id, entry.Element("severity")?.Value ?? "None", references, fixes.ToArray(),
                AdvisoryText.Clean(entry.Element("title")?.Value, 512), AdvisoryText.Clean(entry.Element("description")?.Value, 4096)));
        }
        if (advisories.Count == 0) throw new InvalidDataException("No stable Fedora security advisories.");
        return new(target.Key, archived, advisories.ToArray());
    }
}
