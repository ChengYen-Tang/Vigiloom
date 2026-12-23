using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;

namespace Vigiloom.Gateway.Authentication;

internal sealed class AgentTransportLimits : IDisposable
{
    private readonly ConcurrencyLimiter concurrent;
    private readonly ConcurrencyLimiter? concurrentBatches;

    public AgentTransportLimits(IConfiguration configuration)
    {
        int permits = Math.Clamp(configuration.GetValue("Vigiloom:Agent:Transport:MaxConcurrentRequests", 128), 1, 1024);
        int queueLimit = Math.Clamp(configuration.GetValue("Vigiloom:Agent:Transport:MaxQueuedRequests", 512), 0, 4096);
        int batchPermits = Math.Clamp(configuration.GetValue("Vigiloom:Agent:Transport:MaxConcurrentBatchRequests", 32), 1, permits);
        concurrent = CreateLimiter(permits, queueLimit);
        if (batchPermits < permits) concurrentBatches = CreateLimiter(batchPermits, queueLimit);
    }

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        // A burst of Agent uploads should wait before taking shared transport slots.
        using RateLimitLease? batchSlot = concurrentBatches is not null && context.Request.Path.StartsWithSegments("/api/v1/agent/batches")
            ? await concurrentBatches.AcquireAsync(1, context.RequestAborted)
            : null;
        if (batchSlot is { IsAcquired: false }) { Reject(context); return; }
        using RateLimitLease slot = await concurrent.AcquireAsync(1, context.RequestAborted);
        if (!slot.IsAcquired) { Reject(context); return; }
        AuthenticateResult? authentication = await context.AuthenticateAsync(AgentAuthentication.SchemeName);
        if (!authentication.Succeeded || authentication.Principal is null)
        {
            await context.ChallengeAsync(AgentAuthentication.SchemeName);
            return;
        }
        context.User = authentication.Principal;
        await next(context);
    }

    private static ConcurrencyLimiter CreateLimiter(int permits, int queueLimit) => new(new ConcurrencyLimiterOptions
    {
        PermitLimit = permits,
        QueueLimit = queueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    private static void Reject(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = "5";
    }

    public void Dispose()
    {
        concurrentBatches?.Dispose();
        concurrent.Dispose();
    }
}
