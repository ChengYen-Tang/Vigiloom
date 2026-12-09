using System.Buffers;
using Microsoft.Net.Http.Headers;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Application;

namespace Vigiloom.Resources;

internal static class PingCatalogEndpoint
{
    internal static void MapPingCatalog(this RouteGroupBuilder api) =>
        api.MapGet("/ping-targets", ReadAsync)
            .Produces<PingDeviceSnapshot[]>()
            .Produces(StatusCodes.Status304NotModified);

    private static async Task<IResult> ReadAsync(Guid? deviceId, bool? conditional, HttpContext context,
        PingCatalog catalog, DevicePingSource source, CancellationToken token)
    {
        if (conditional != true || deviceId.HasValue) return Results.Ok(source.ReadEnabledAsync(token, deviceId));

        IList<EntityTagHeaderValue> requested = context.Request.GetTypedHeaders().IfNoneMatch;
        byte[]? previous = requested.Count == 1 ? ReadRevision(requested[0]) : null;
        PingCatalogResult result = await catalog.ReadAsync(previous, token);
        EntityTagHeaderValue current = new($"\"{result.Revision}\"", isWeak: true);
        context.Response.GetTypedHeaders().ETag = current;
        context.Response.Headers.CacheControl = "no-cache";
        if (result.Devices is null || requested.Any(tag => tag.Equals(EntityTagHeaderValue.Any) || tag.Compare(current, useStrongComparison: false)))
            return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.Ok(result.Devices);
    }

    private static byte[]? ReadRevision(EntityTagHeaderValue tag)
    {
        ReadOnlySpan<char> text = tag.Tag.AsSpan();
        if (text.Length != 66) return null;
        byte[] bytes = new byte[32];
        return Convert.FromHexString(text[1..^1], bytes, out _, out _) == OperationStatus.Done ? bytes : null;
    }
}
