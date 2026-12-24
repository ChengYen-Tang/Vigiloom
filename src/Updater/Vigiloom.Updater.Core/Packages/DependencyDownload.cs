using Vigiloom.BuildingBlocks.Networking;

namespace Vigiloom.Updater.Core.Packages;

public static class DependencyDownload
{
    public static async Task FetchAsync(string server, string name, string destination, string credential, CancellationToken token)
    {
        if (!Uri.TryCreate(server.TrimEnd('/') + "/", UriKind.Absolute, out Uri? gateway) ||
            !ServerConnection.IsHttp(gateway) || gateway.UserInfo.Length != 0 || gateway.Query.Length != 0 || gateway.Fragment.Length != 0 ||
            name is not ("yara32.zip" or "yara64.zip" or "sysmon.zip" or "vc-x64.exe" or "vc-x86.exe"))
            throw new ArgumentException("Invalid Gateway or dependency.");
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(gateway, "api/v1/agent/dependencies/" + name));
        request.Headers.Authorization = new("Bearer", credential);
        using HttpResponseMessage response = await UpdateHttp.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using Stream input = await response.Content.ReadAsStreamAsync(token);
        await using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true);
        byte[] buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Position + count > 64 * 1024 * 1024) throw new InvalidDataException("Dependency too large.");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }
}
