using NetPace.Core;
using NetPace.Core.Clients.Ookla;
using NetPace.Core.Clients.Testing;
using System.Net;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Network.Application.SpeedTests;

namespace Vigiloom.Network.Tests;

[TestClass]
public sealed class SpeedMeasurementDurationTests
{
    public TestContext TestContext { get; set; } = null!;
    private static OoklaServer Server() => new() { Id = 1, Url = "http://speedtest.example.com:8080/speedtest/upload.php", Location = "Taipei", Sponsor = "Example", Country = "Taiwan", Latitude = 25, Longitude = 121 };
    private static SpeedTestResult Sample() => new() { BytesProcessed = 1_048_576, ElapsedMilliseconds = 2000, RequestsSucceeded = 1, RequestsFailed = 0, Latency = null };

    [TestMethod]
    public void Concurrency_GrowsWithThroughputWithinConnectionLimits()
    {
        Assert.AreEqual(4, SpeedMeasurementMath.NextDownloadConcurrency(4, 4, 1_000_000, 1000));
        Assert.AreEqual(12, SpeedMeasurementMath.NextDownloadConcurrency(4, 4, 100_000_000, 1000));
        Assert.AreEqual(6, SpeedMeasurementMath.NextDownloadConcurrency(4, 1, 100_000_000, 1000));
    }

    [TestMethod]
    public void Stability_WaitsFiveSecondsAndIgnoresWarmup()
    {
        SpeedStability window = new();
        long bytes = 0;
        for (int interval = 1; interval < 10; interval++)
        {
            bytes += interval <= 2 ? 100 : 1000;
            Assert.IsFalse(window.Record(interval * 500, bytes));
        }
        Assert.IsTrue(window.Record(5000, bytes + 1000));
    }

    [TestMethod]
    [DataRow(0, 1000)]
    [DataRow(500, 1000)]
    [DataRow(2000, 2000)]
    public void Stability_RequiresFreshWindowAfterStallFluctuationOrMissedSample(int increment, int duration)
    {
        SpeedStability window = new();
        for (int i = 1; i <= 5; i++) window.Record(i * 1000, i * 1000);
        Assert.IsFalse(window.Record(5000 + duration, 5000 + increment));
        for (int i = 1; i <= 4; i++)
            Assert.AreEqual(i == 4, window.Record(5000 + duration + i * 1000, 5000 + increment + i * 1000));
    }

    [TestMethod]
    public async Task MeasureAsync_WithoutStabilityEvidenceWaitsForFifteenSecondsInEachDirection()
    {
        OoklaServer server = Server();
        int downloadCount = 0;
        int uploadCount = 0;
        SpeedTestMock service = new()
        {
            GetServersAsyncFunc = _ => Task.FromResult<IServer[]>([server]),
            GetFastestServerByLatencyAsyncFunc = (_, _, _) => Task.FromResult(SpeedLatencySample.Create(server, 2)),
            GetServerLatencyAsyncFunc = (_, _, _) => Task.FromResult(SpeedLatencySample.Create(server, 2)),
            GetDownloadSpeedAsyncFunc = (_, _, _) => { downloadCount++; return Task.FromResult(Sample()); },
            GetUploadSpeedAsyncFunc = (_, _, _) => { uploadCount++; return Task.FromResult(Sample()); }
        };
        SpeedMeasurement? result = await SpeedProbeTestFactory.Create(service).MeasureAsync(new(Guid.CreateVersion7(), Guid.CreateVersion7(), 100, 60), CancellationToken.None);
        Assert.AreEqual(SpeedTestState.Success, result.State);
        Assert.AreEqual(8, downloadCount);
        Assert.AreEqual(8, uploadCount);
        Assert.AreEqual(4.194304d, result.DownloadMbps!.Value, 0.000001d);
    }

    [TestMethod]
    public async Task MeasureAsync_ShortUnconfirmedWindowIsPartial()
    {
        OoklaServer server = Server();
        SpeedTestMock service = new()
        {
            GetServersAsyncFunc = _ => Task.FromResult<IServer[]>([server]),
            GetFastestServerByLatencyAsyncFunc = (_, _, _) => Task.FromResult(SpeedLatencySample.Create(server, 2)),
            GetServerLatencyAsyncFunc = (_, _, _) => Task.FromResult(SpeedLatencySample.Create(server, 2)),
            GetDownloadSpeedAsyncFunc = (_, _, _) => Task.FromResult(Sample()),
            GetUploadSpeedAsyncFunc = (_, _, _) => Task.FromResult(Sample())
        };
        SpeedMeasurement result = await SpeedProbeTestFactory.Create(service).MeasureAsync(new(Guid.CreateVersion7(), Guid.CreateVersion7(), 2, 60), CancellationToken.None);
        Assert.AreEqual(SpeedTestState.Partial, result.State);
        Assert.AreEqual("short_sample", result.DiagnosticCode);
        Assert.IsNotNull(result.DownloadMbps);
        Assert.IsNotNull(result.UploadMbps);
    }

    [TestMethod]
    [Timeout(15000, CooperativeCancellation = true)]
    public async Task MeasureAsync_DefaultStartsFourParallelDownloadRequests()
    {
        ConcurrentDownloadHandler handler = new();
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Task<SpeedMeasurement> pending = new SpeedtestNetProbe(new HandlerFactory(handler)).MeasureAsync(
            new(Guid.CreateVersion7(), Guid.CreateVersion7(), 200, 60), cancellation.Token);
        try
        {
            await handler.FourStarted.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.CancellationToken);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
        Assert.AreEqual(SpeedTestState.Cancelled, (await pending).State);
    }

    private sealed class HandlerFactory(ConcurrentDownloadHandler handler) : IHttpMessageHandlerFactory
    {
        public HttpMessageHandler CreateHandler(string name) => handler;
    }

    private sealed class ConcurrentDownloadHandler : HttpMessageHandler
    {
        private int started;
        public TaskCompletionSource FourStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/js/config-sdk")
                return new(HttpStatusCode.OK) { Content = new StringContent("""
                    {"servers":[{"url":"http://speedtest.example.com:8080/speedtest/upload.php","lat":"25","lon":"121","name":"Taipei","country":"Taiwan","sponsor":"Example","id":"1"}]}
                    """), RequestMessage = request };
            if (path.EndsWith("latency.txt", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent("test=test"), RequestMessage = request };
            if (path.EndsWith(".jpg", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref started) == 4) FourStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            throw new InvalidOperationException("Unexpected test request.");
        }
    }
}
