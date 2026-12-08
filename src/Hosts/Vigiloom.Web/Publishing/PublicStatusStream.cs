using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

/// <summary>Streams only freshly reauthorized public resource projections.</summary>
internal sealed class PublicStatusStream(PublicationResourceKind kind, Guid id, PublicReader reader, PublicStreamAdmission admission) : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        if (!await admission.Slots.WaitAsync(0, context.RequestAborted))
        {
            context.Response.Headers.RetryAfter = "15";
            await Results.Problem(statusCode: 503, title: "Public subscriptions are busy; please retry.").ExecuteAsync(context);
            return;
        }

        using CancellationTokenSource expiry = new(admission.Lifetime, admission.Clock);
        CancellationToken clientDisconnected = context.RequestAborted;
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(clientDisconnected, expiry.Token);
        using CancellationTokenRegistration abortExpiredResponse = expiry.Token.Register(() =>
        {
            if (context.Response.HasStarted) context.Abort();
        });
        context.RequestAborted = lifetime.Token;
        try
        {
            PublicStatusUpdate? initial = await ReadBoundedAsync(lifetime.Token);
            if (initial is null) { await Results.NotFound().ExecuteAsync(context); return; }
            context.Response.Headers.CacheControl = "no-store";
            await TypedResults.ServerSentEvents(Events(initial, lifetime.Token)).ExecuteAsync(context);
        }
        catch (OperationCanceledException) when (clientDisconnected.IsCancellationRequested) { }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested)
        {
            if (context.Response.HasStarted) context.Abort();
            else
            {
                context.RequestAborted = clientDisconnected;
                context.Response.Headers.RetryAfter = "15";
                await Results.Problem(statusCode: 503, title: "The public subscription expired; please retry.").ExecuteAsync(context);
            }
        }
        catch (TimeoutException)
        {
            if (context.Response.HasStarted) context.Abort();
            else
            {
                context.Response.Headers.RetryAfter = "15";
                await Results.Problem(statusCode: 503, title: "The public status request timed out; please retry.").ExecuteAsync(context);
            }
        }
        finally
        {
            context.RequestAborted = clientDisconnected;
            admission.Slots.Release();
        }
    }

    private async IAsyncEnumerable<SseItem<PublicStatusUpdate>> Events(PublicStatusUpdate initial,
        [EnumeratorCancellation] CancellationToken token)
    {
        yield return new(initial, "status");
        using PeriodicTimer timer = new(admission.Interval, admission.Clock);
        while (await timer.WaitForNextTickAsync(token))
        {
            PublicStatusUpdate? current = await ReadBoundedAsync(token);
            if (current is null)
            {
                yield return new(new(null, null, null), "unavailable");
                yield break;
            }
            yield return new(current, "status");
        }
    }

    private async Task<PublicStatusUpdate?> ReadBoundedAsync(CancellationToken token)
    {
        using CancellationTokenSource timeout = new(admission.ReadTimeout, admission.Clock);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try { return await ReadAsync(deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(); }
    }

    private async Task<PublicStatusUpdate?> ReadAsync(CancellationToken token) => kind switch
    {
        PublicationResourceKind.Device => await reader.DeviceAsync(id, token) is PublicDevice device ? new(device, null, null) : null,
        PublicationResourceKind.Service => await reader.ServiceAsync(id, token) is PublicService service ? new(null, service, null) : null,
        PublicationResourceKind.Group => await reader.GroupAsync(id, token) is PublicGroup group ? new(null, null, group) : null,
        _ => null
    };
}
