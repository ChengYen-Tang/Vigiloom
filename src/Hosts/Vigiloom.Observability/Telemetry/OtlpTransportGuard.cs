using System.Threading.RateLimiting;

namespace Vigiloom.Observability.Telemetry;

internal sealed class OtlpConcurrency(int permitLimit, int queueLimit) : IDisposable
{
    private readonly ConcurrencyLimiter limiter = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = permitLimit,
        QueueLimit = queueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    internal ValueTask<RateLimitLease> AcquireAsync(CancellationToken token) => limiter.AcquireAsync(1, token);
    internal long QueuedRequests => limiter.GetStatistics()?.CurrentQueuedCount ?? throw new InvalidOperationException("OTLP queue statistics unavailable.");

    public void Dispose() => limiter.Dispose();
}

/// <summary>Bounds OTLP work, including authentication and body read, before entering the endpoint.</summary>
internal sealed class OtlpTransportGuard(RequestDelegate next, OtlpConcurrency concurrency)
{
    public Task InvokeAsync(HttpContext context) => context.Request.Path.StartsWithSegments(OtlpHttpEndpoints.Prefix) ||
        context.Request.Path.StartsWithSegments(SelfOtlpEndpoints.Prefix)
        ? ProcessAsync(context, next, concurrency, TimeSpan.FromSeconds(30))
        : next(context);

    internal static async Task ProcessAsync(HttpContext context, RequestDelegate next, OtlpConcurrency concurrency, TimeSpan timeout)
    {
        CancellationToken original = context.RequestAborted;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(original);
        deadline.CancelAfter(timeout);
        try
        {
            // Waiting requests have the same end-to-end deadline and have not started authentication or body reads.
            using RateLimitLease lease = await concurrency.AcquireAsync(deadline.Token);
            if (!lease.IsAcquired)
            {
                context.Response.Headers.RetryAfter = "1";
                await OtlpResponse.Failure(StatusCodes.Status503ServiceUnavailable, "Receiver capacity is busy; retry later.").ExecuteAsync(context);
                return;
            }
            deadline.Token.ThrowIfCancellationRequested();
            context.RequestAborted = deadline.Token;
            await next(context);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !original.IsCancellationRequested && !context.Response.HasStarted)
        {
            context.RequestAborted = original;
            context.Response.Headers.RetryAfter = "1";
            await OtlpResponse.Failure(StatusCodes.Status503ServiceUnavailable, "Receiver deadline exceeded; retry later.").ExecuteAsync(context);
        }
        finally { context.RequestAborted = original; }
    }
}
