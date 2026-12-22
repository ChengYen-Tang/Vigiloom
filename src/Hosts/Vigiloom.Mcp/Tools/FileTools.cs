using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Workspace;

namespace Vigiloom.Mcp.Tools;

internal sealed class FileTools(IHttpClientFactory clients)
{
    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(ReadOnly = true, UseStructuredContent = true)]
    [Description("Get the path for a cached Agent installer. The client must use its existing MCP authentication on this Gateway. Never put credentials in tool arguments.")]
    public static FileTransfer GetAgentInstaller(string version, string runtimeIdentifier) =>
        new("GET", "/mcp/files/" + InstallerPath(version, runtimeIdentifier));

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = false, UseStructuredContent = true)]
    [Description("Cache an installer from the Agent release catalog. Use read_agent_releases.get_agent_installer for the download path.")]
    public async Task<PackageDownload> CacheAgentInstaller(string version, string runtimeIdentifier, CancellationToken token)
    {
        using HttpClient client = clients.CreateClient("installers");
        using HttpResponseMessage response = await client.PostAsync("internal/v1/" + InstallerPath(version, runtimeIdentifier), null, token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return new(false);
        response.EnsureSuccessStatusCode();
        return new(true);
    }

    [Authorize(Roles = WorkspaceAccess.Administrator)]
    [McpServerTool(Destructive = true, UseStructuredContent = true)]
    [Description("Prepare an offline KEV import. Confirm the source and file before uploading. POST raw file bytes (up to 64 MiB) to this Gateway with existing MCP authentication. Only the POST performs the import.")]
    public static FileTransfer PrepareKevImport(Guid sourceId) => sourceId.Version == 7
        ? new("POST", $"/mcp/files/kev/{sourceId:D}") : throw new McpException("Invalid source ID.");

    internal static string InstallerPath(string version, string rid)
    {
        if (version is not { Length: > 0 and <= 128 } || !char.IsAsciiDigit(version[0]) ||
            !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') || !AgentPlatform.IsValid(rid))
            throw new McpException("Use a version and platform from the release catalog.");
        return $"agent-installers/{version}/{rid}";
    }
}

internal sealed record FileTransfer(string Method, string Path);
