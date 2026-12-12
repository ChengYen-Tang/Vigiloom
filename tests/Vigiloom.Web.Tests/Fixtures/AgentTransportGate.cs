using System.IO.Compression;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Web.Tests.Fixtures;

/// <summary>Controls temporary transport failures during a real Agent update test.</summary>
internal sealed class AgentTransportGate : IStartupFilter
{
    private readonly TaskCompletionSource<byte[]> blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<byte[]> retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int settingsRejections;
    private volatile bool reject = true;
    private volatile bool rejectSettings;

    internal Task<byte[]> Blocked => blocked.Task;
    internal Task<byte[]> Retried => retried.Task;
    internal int SettingsRejections => Volatile.Read(ref settingsRejections);
    internal void Allow() => reject = false;
    internal void BlockSettings() => rejectSettings = true;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, following) =>
        {
            if (rejectSettings && context.Request.Path.StartsWithSegments("/api/v1/agent/channel"))
            {
                // The service restarts in this scenario and must retry settings through HTTP while the hub is unavailable.
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (rejectSettings && context.Request.Method == "GET" && context.Request.Path == "/api/v1/agent/settings")
            {
                Interlocked.Increment(ref settingsRejections);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (context.Request.Method != "POST" || context.Request.Path != "/api/v1/agent/batches")
            {
                await following(context);
                return;
            }

            using MemoryStream wire = new();
            await context.Request.Body.CopyToAsync(wire, context.RequestAborted);
            wire.Position = 0;
            using MemoryStream decoded = new();
            if (context.Request.Headers.ContentEncoding.ToString() == "gzip")
            {
                using GZipStream gzip = new(wire, CompressionMode.Decompress, leaveOpen: true);
                await gzip.CopyToAsync(decoded, context.RequestAborted);
            }
            else await wire.CopyToAsync(decoded, context.RequestAborted);
            byte[] payload = decoded.ToArray();
            if (AgentMetricBatchCodec.TryRead(payload, out _))
            {
                if (reject)
                {
                    blocked.TrySetResult(payload);
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
                if (blocked.Task.IsCompletedSuccessfully && payload.AsSpan().SequenceEqual(blocked.Task.Result))
                    retried.TrySetResult(payload);
            }
            wire.Position = 0;
            context.Request.Body = wire;
            await following(context);
        });
        next(app);
    };
}
