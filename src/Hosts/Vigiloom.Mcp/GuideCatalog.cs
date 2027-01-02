using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Vigiloom.Mcp;

internal static class GuideCatalog
{
    public static IReadOnlyList<McpServerResource> Resources { get; } =
    [
        Guide("monitoring", "Choose scope, review health, alerts and public visibility"),
        Guide("investigation", "Correlate incidents and distinguish outages from missing data"),
        Guide("diagnostics", "Diagnose Vigiloom itself, including Self, deployment and MCP failures"),
        Guide("issues", "Prepare a redacted Vigiloom bug report and submit it to GitHub with user approval"),
        Guide("network", "Investigate Ping, packet loss and speed tests"),
        Guide("host", "Analyze host metrics, inventory and Windows or Linux logs"),
        Guide("virtualization", "Inspect Hyper-V, KVM and standalone ESXi guest snapshots and ESXi host monitoring"),
        Guide("agent", "Check Agent settings, delivery, installation, upgrades and rollback"),
        Guide("observability", "Trace application health, instances, OTLP, logs and incidents"),
        Guide("security", "Review patch exposure, detections, baselines, integrity and scans"),
        Guide("reporting", "Export, paginate and analyze CSV or ZIP data"),
        Guide("management", "Manage devices, groups, applications and public access"),
        Guide("operations", "Inspect platform jobs, schedules, notifications, audit and retention")
    ];

    public static string Instructions { get; } = Read("instructions") + "\n\n" +
        string.Join("\n", Resources.Select(resource => resource.ProtocolResourceTemplate)
            .Select(guide => $"- {guide.UriTemplate} — {guide.Description}"));

    private static McpServerResource Guide(string topic, string description)
    {
        string uri = $"vigiloom://guides/{topic}";
        string text = Read(topic);
        return McpServerResource.Create(
            () => new TextResourceContents { Uri = uri, MimeType = "text/markdown", Text = text },
            new McpServerResourceCreateOptions
            {
                Name = topic, UriTemplate = uri, Description = description, MimeType = "text/markdown"
            });
    }

    private static string Read(string topic)
    {
        using Stream stream = typeof(GuideCatalog).Assembly.GetManifestResourceStream($"Guides/{topic}.md")
            ?? throw new InvalidOperationException($"Missing embedded MCP guide '{topic}'.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd().Trim();
    }
}
