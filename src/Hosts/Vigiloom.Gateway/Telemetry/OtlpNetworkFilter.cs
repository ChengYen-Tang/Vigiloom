using System.Net;
using System.Text.Json;
using Vigiloom.Contracts.Services;
using Vigiloom.Gateway.Authentication;

namespace Vigiloom.Gateway.Telemetry;

internal sealed class OtlpNetworkFilter(IHttpClientFactory clients, TimeProvider clock,
    ILogger<OtlpNetworkFilter> logger) : IDisposable
{
    private sealed record Snapshot(long Loaded, bool AllowAll, IPNetwork[]? Networks);
    private readonly SemaphoreSlim refresh = new(1);
    private volatile Snapshot? current;

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        Snapshot policy = Fresh() ?? await RefreshAsync(context.RequestAborted);
        if (policy.Networks is null)
        {
            await OtlpErrors.WriteAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }
        if (!policy.AllowAll && !Matches(context.Connection.RemoteIpAddress, policy.Networks))
        {
            await OtlpErrors.WriteAsync(context, StatusCodes.Status403Forbidden);
            return;
        }
        await next(context);
    }

    private static bool Matches(IPAddress? address, IPNetwork[] networks)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        foreach (IPNetwork network in networks)
            if (network.Contains(address)) return true;
        return false;
    }

    private Snapshot? Fresh() => current is { } value &&
        clock.GetElapsedTime(value.Loaded) < TimeSpan.FromSeconds(value.Networks is null ? 1 : 5) ? value : null;

    private async Task<Snapshot> RefreshAsync(CancellationToken token)
    {
        await refresh.WaitAsync(token);
        try
        {
            if (Fresh() is { } cached) return cached;
            using HttpClient client = clients.CreateClient(SourceAuthentication.SchemeName);
            client.Timeout = TimeSpan.FromSeconds(3);
            long started = clock.GetTimestamp();
            OtlpNetworks? policy = await client.GetFromJsonAsync<OtlpNetworks>(OtlpNetworks.Path, token);
            if (policy?.Networks is null || !policy.AllowAll && policy.Networks.Length == 0)
                throw new JsonException("Missing OTLP network policy.");
            return current = new(started, policy.AllowAll, Array.ConvertAll(policy.Networks, IPNetwork.Parse));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException or FormatException or ArgumentException)
        {
            logger.LogWarning(error, "Unable to refresh OTLP networks. External exports are temporarily unavailable.");
            return current = new(clock.GetTimestamp(), false, null);
        }
        finally { refresh.Release(); }
    }

    public void Dispose() => refresh.Dispose();
}
