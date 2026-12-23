using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml;
using NetPace.Core;

namespace Vigiloom.Network.Application.SpeedTests;

// NetPace exposes server identity and URL, but the history also needs the provider's location metadata.
internal sealed class SpeedServer : Server
{
    public string? Country { get; init; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

internal static class SpeedServerDiscovery
{
    internal static async Task<IServer[]> RankServersAsync(ISpeedTestService service, IEnumerable<IServer> candidates,
        CancellationToken token)
    {
        using CancellationTokenSource screeningDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        screeningDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        IServer[] tested = candidates.Where(server => server.Id is > 0).DistinctBy(server => server.Id).Take(10).ToArray();
        (IServer Server, double? Latency)[] results = await Task.WhenAll(tested.Select(async server =>
        {
            int successes = 0;
            try
            {
                InlineProgress<RequestDiagnostic> diagnostics = new(request =>
                {
                    if (request.Outcome == RequestOutcome.Succeeded) Interlocked.Increment(ref successes);
                });
                LatencyTestResult result = await service.GetServerLatencyAsync(server, null, diagnostics, screeningDeadline.Token);
                return (Server: server, Latency: Volatile.Read(ref successes) > 0 && double.IsFinite(result.LatencyMilliseconds) && result.LatencyMilliseconds >= 0
                    ? (double?)result.LatencyMilliseconds : null);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (Server: server, Latency: (double?)null); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or ArgumentException)
            {
                return (Server: server, Latency: (double?)null);
            }
        }));
        token.ThrowIfCancellationRequested();
        return results.Where(result => result.Latency.HasValue).OrderBy(result => result.Latency).Select(result => result.Server).ToArray();
    }

    // This endpoint is not documented as a stable public API. Never use its clientAuth
    // token or infer that its server isp_id has the same semantics as the client ispId.
    internal static async Task<IServer[]> GetSuggestedServersAsync(HttpClient transport, CancellationToken token, int? serverId = null)
    {
        using CancellationTokenSource requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        requestDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            string url = serverId is null ? "https://www.speedtest.net/api/js/config-sdk" :
                $"https://www.speedtest.net/api/js/config-sdk?server_ids%5B%5D={serverId.Value.ToString(CultureInfo.InvariantCulture)}";
            using HttpResponseMessage response = await transport.GetAsync(url, requestDeadline.Token);
            response.EnsureSuccessStatusCode();
            using Stream content = await response.Content.ReadAsStreamAsync(requestDeadline.Token);
            using JsonDocument json = await JsonDocument.ParseAsync(content, cancellationToken: requestDeadline.Token);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("servers", out JsonElement servers) || servers.ValueKind != JsonValueKind.Array) return [];
            List<IServer> candidates = new();
            foreach (JsonElement item in servers.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? Value(string name) => item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (ParseServer(Value) is SpeedServer server) candidates.Add(server);
                if (candidates.Count == 20) break;
            }
            return [.. candidates];
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return []; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) { return []; }
    }

    internal static async Task<IServer[]> GetDirectoryAsync(HttpClient transport, CancellationToken token)
    {
        using HttpResponseMessage response = await transport.GetAsync("https://c.speedtest.net/speedtest-servers-static.php", token);
        response.EnsureSuccessStatusCode();
        using Stream content = await response.Content.ReadAsStreamAsync(token);
        using XmlReader reader = XmlReader.Create(content, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        Func<string, string?> attribute = reader.GetAttribute;
        List<IServer> servers = [];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && reader.Name == "server" && ParseServer(attribute) is SpeedServer server)
                servers.Add(server);
        }
        return [.. servers];
    }

    private static SpeedServer? ParseServer(Func<string, string?> value)
    {
        if (!int.TryParse(value("id"), NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0 ||
            !double.TryParse(value("lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
            !double.TryParse(value("lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)) return null;
        SpeedServer server = new()
        {
            Id = id, Url = value("url") ?? "", Location = value("name") ?? "",
            Sponsor = value("sponsor") ?? "", Country = value("country"), Latitude = lat, Longitude = lon
        };
        return IsValidCandidate(server) ? server : null;
    }

    internal static bool IsValidCandidate(IServer server) => Uri.TryCreate(server.Url, UriKind.Absolute, out Uri? uri)
        && uri.Scheme is "http" or "https" && uri.Port is 80 or 443 or 8080 && string.IsNullOrEmpty(uri.UserInfo)
        && !IPAddress.TryParse(uri.Host, out _) && uri.AbsolutePath.StartsWith("/speedtest/", StringComparison.OrdinalIgnoreCase)
        && server.Location.Length <= 100 && server.Sponsor.Length <= 100 && server is not SpeedServer { Country.Length: > 100 };

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

}
