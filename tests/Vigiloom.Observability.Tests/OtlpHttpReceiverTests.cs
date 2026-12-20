using System.Security.Claims;
using System.Threading.RateLimiting;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Telemetry;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class OtlpHttpReceiverTests
{
    public TestContext TestContext { get; set; } = null!;
    [TestMethod]
    public async Task UsesAuthenticatedSourceAndAcknowledgesOnlyAfterExport()
    {
        Guid sourceId = Guid.CreateVersion7();
        DefaultHttpContext context = Context(sourceId);
        bool called = false;
        IResult result = await OtlpHttpReceiver.ReceiveAsync(context, ExportLogsServiceRequest.Parser,
            (AuthenticatedSource actual, ExportLogsServiceRequest _, CancellationToken _) =>
            {
                called = true;
                Assert.AreEqual(sourceId, actual.SourceId);
                return Task.FromResult(new ExportResult(ExportStatus.Retry, 0, TimeSpan.FromSeconds(2)));
            }, _ => new ExportLogsServiceResponse(), CancellationToken.None);
        await result.ExecuteAsync(context);
        Assert.IsTrue(called);
        Assert.AreEqual(503, context.Response.StatusCode);
        Assert.AreEqual("2", context.Response.Headers.RetryAfter.ToString());
    }

    [TestMethod]
    public async Task QueuesWithinCapacityAndRejectsOverflowWithoutCallingExport()
    {
        bool called = false;
        Task<ExportResult> Export(AuthenticatedSource source, ExportLogsServiceRequest request, CancellationToken token)
        {
            called = true;
            return Task.FromResult(new ExportResult(ExportStatus.Complete, 0));
        }
        DefaultHttpContext anonymous = Context(null);
        IResult denied = await OtlpHttpReceiver.ReceiveAsync(anonymous, ExportLogsServiceRequest.Parser,
            Export, _ => new ExportLogsServiceResponse(), CancellationToken.None);
        await denied.ExecuteAsync(anonymous);
        Assert.AreEqual(401, anonymous.Response.StatusCode);
        using OtlpConcurrency concurrency = new(permitLimit: 1, queueLimit: 1);
        using RateLimitLease active = await concurrency.AcquireAsync(TestContext.CancellationToken);
        DefaultHttpContext waiting = Context(Guid.CreateVersion7());
        Task queued = OtlpTransportGuard.ProcessAsync(waiting, _ => { called = true; return Task.CompletedTask; },
            concurrency, TimeSpan.FromSeconds(30));
        Assert.IsFalse(queued.IsCompleted);
        DefaultHttpContext busy = Context(Guid.CreateVersion7());
        await OtlpTransportGuard.ProcessAsync(busy, _ => { called = true; return Task.CompletedTask; },
            concurrency, TimeSpan.FromSeconds(30));
        Assert.AreEqual(503, busy.Response.StatusCode);
        Assert.AreEqual("1", busy.Response.Headers.RetryAfter.ToString());
        Assert.IsFalse(called);
        active.Dispose();
        await queued.WaitAsync(TestContext.CancellationToken);
        Assert.IsTrue(called);
    }

    [TestMethod]
    public async Task PassesServiceNamespaceToAuthenticatedExport()
    {
        DefaultHttpContext? context = Context(Guid.CreateVersion7());
        Resource resource = new();
        resource.Attributes.Add(new KeyValue { Key = "service.namespace", Value = new AnyValue { StringValue = "payments" } });
        ExportLogsServiceRequest request = new();
        request.ResourceLogs.Add(new ResourceLogs { Resource = resource });
        context.Request.Body = new MemoryStream(request.ToByteArray());
        bool seen = false;
        IResult result = await OtlpHttpReceiver.ReceiveAsync(context, ExportLogsServiceRequest.Parser,
            (AuthenticatedSource _, ExportLogsServiceRequest actual, CancellationToken _) =>
            {
                seen = actual.ResourceLogs[0].Resource.Attributes[0].Value.StringValue == "payments";
                return Task.FromResult(new ExportResult(ExportStatus.Complete, 0));
            }, _ => new ExportLogsServiceResponse(), TestContext.CancellationToken);
        await result.ExecuteAsync(context);
        Assert.IsTrue(seen);
        Assert.AreEqual(200, context.Response.StatusCode);
    }

    [TestMethod]
    public async Task DeadlineCancelsWorkAndReleasesSlot()
    {
        using OtlpConcurrency concurrency = new(permitLimit: 1, queueLimit: 0);
        DefaultHttpContext context = Context(Guid.CreateVersion7());
        bool canceled = false;
        await OtlpTransportGuard.ProcessAsync(context, async c =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, c.RequestAborted); }
            catch (OperationCanceledException) { canceled = true; throw; }
        }, concurrency, TimeSpan.FromMilliseconds(50));
        Assert.IsTrue(canceled);
        Assert.AreEqual(503, context.Response.StatusCode);
        using RateLimitLease next = await concurrency.AcquireAsync(TestContext.CancellationToken);
        Assert.IsTrue(next.IsAcquired);
        Assert.AreEqual("1", context.Response.Headers.RetryAfter.ToString());
    }

    [TestMethod]
    public async Task ExpiredWaiterReleasesQueueCapacityWithoutEnteringPipeline()
    {
        using OtlpConcurrency concurrency = new(permitLimit: 1, queueLimit: 1);
        Task queued;
        using (RateLimitLease active = await concurrency.AcquireAsync(TestContext.CancellationToken))
        {
            DefaultHttpContext context = Context(Guid.CreateVersion7());
            await OtlpTransportGuard.ProcessAsync(context, _ => throw new AssertFailedException("Expired request entered the pipeline."),
                concurrency, TimeSpan.FromMilliseconds(50));
            Assert.AreEqual(503, context.Response.StatusCode);
            Assert.AreEqual("1", context.Response.Headers.RetryAfter.ToString());

            // The limiter can complete the canceled wait before its callback releases the queue slot.
            using CancellationTokenSource released = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            released.CancelAfter(TimeSpan.FromSeconds(5));
            while (concurrency.QueuedRequests != 0)
                await Task.Delay(1, released.Token);
            DefaultHttpContext next = Context(Guid.CreateVersion7());
            queued = OtlpTransportGuard.ProcessAsync(next, _ => Task.CompletedTask, concurrency, TimeSpan.FromSeconds(30));
            Assert.IsFalse(queued.IsCompleted);
        }
        await queued.WaitAsync(TestContext.CancellationToken);
    }

    private static DefaultHttpContext Context(Guid? source)
    {
        DefaultHttpContext? context = new();
        context.Request.ContentType = OtlpResponse.ContentType;
        context.Request.Body = new MemoryStream();
        context.Response.Body = new MemoryStream();
        if (source is not null)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, source.Value.ToString()), new Claim("vigiloom:source-version", Convert.ToBase64String(new byte[8]))], "test"));
        return context;
    }
}
