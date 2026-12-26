using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using Vigiloom.Contracts.Resources;
using Vigiloom.Network.Application;

namespace Vigiloom.Network.Tests;

[TestClass]
public sealed class RemoteDevicePingSourceTests
{
    public TestContext TestContext { get; set; } = null!;
    [TestMethod]
    public async Task ReadsAndVerifiesTargetsFromResourceService()
    {
        Guid id = Guid.CreateVersion7();
        Guid other = Guid.CreateVersion7();
        byte[] version = [1, 2, 3];
        int requests = 0;
        Handler handler = new(async request =>
        {
            requests++;
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/internal/v1/ping-targets")
            {
                Assert.IsTrue(request.RequestUri.Query is "" || request.RequestUri.Query == $"?deviceId={id:D}");
                // Older Resources instances can ignore the filter during a rolling update.
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new[] { new PingDeviceSnapshot(other, version, ["other.example"]), new(id, version, ["example.org"]) })
                };
            }
            if (request.Method == HttpMethod.Post)
            {
                Assert.AreEqual("/internal/v1/ping-targets/verify", request.RequestUri!.AbsolutePath);
                PingTargetVerification? target = await request.Content!.ReadFromJsonAsync<PingTargetVerification>(cancellationToken: TestContext.CancellationToken);
                Assert.IsNotNull(target);
                Assert.AreEqual(id, target.DeviceId);
                Assert.AreSequenceEqual(version, target.Version);
                if (request.RequestUri.Query == "?statusOnly=true")
                    return new HttpResponseMessage(target.Target == "example.org" ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
                Assert.AreEqual("", request.RequestUri.Query);
                return target.Target == "example.org"
                    ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceMonitoringContext("Verified", [])) }
                    : new(HttpStatusCode.NotFound);
            }
            Assert.AreEqual($"/internal/v1/devices/{id:D}/monitoring-context", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceMonitoringContext("Example", [])) };
        });
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources/") };
        RemoteDevicePingSource source = new(client);
        List<PingDeviceSnapshot> found = new();
        await foreach (PingDeviceSnapshot? item in source.ReadEnabledAsync(TestContext.CancellationToken)) found.Add(item);
        Assert.AreSequenceEqual(new[] { other, id }, found.Select(item => item.Id).ToArray());
        found.Clear();
        await foreach (PingDeviceSnapshot item in source.ReadEnabledAsync(TestContext.CancellationToken, id)) found.Add(item);
        Assert.AreEqual(id, Assert.ContainsSingle(found).Id);
        Assert.IsTrue(await source.IsCurrentAsync(id, version, "example.org", TestContext.CancellationToken));
        Assert.IsFalse(await source.IsCurrentAsync(id, version, "old.example.org", TestContext.CancellationToken));
        int previousRequests = requests;
        DeviceMonitoringContext? verified = await source.VerifyAsync(new(id, version, "example.org"), TestContext.CancellationToken);
        Assert.IsNotNull(verified);
        Assert.AreEqual("Verified", verified.Name);
        Assert.IsNull(await source.VerifyAsync(new(id, version, "old.example.org"), TestContext.CancellationToken));
        Assert.AreEqual(previousRequests + 2, requests);
        Assert.AreEqual("Example", (await source.GetContextAsync(id, TestContext.CancellationToken)).Name);
    }

    [TestMethod]
    public async Task CatalogRetainsOnlyAppliedRevisionAcrossRollout()
    {
        PingDeviceSnapshot device = new(Guid.CreateVersion7(), new byte[8], ["router.example"]);
        EntityTagHeaderValue revision = new("\"fresh\"");
        int calls = 0;
        int applications = 0;
        Handler handler = new(request =>
        {
            Assert.AreEqual("/internal/v1/ping-targets?conditional=true", request.RequestUri!.PathAndQuery);
            calls++;
            if (calls == 3)
            {
                Assert.AreEqual(revision, Assert.ContainsSingle(request.Headers.IfNoneMatch));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified) { Headers = { ETag = revision } });
            }
            if (calls == 4) Assert.AreEqual(revision, Assert.ContainsSingle(request.Headers.IfNoneMatch));
            if (calls <= 2) Assert.IsEmpty(request.Headers.IfNoneMatch);
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { device }) };
            if (calls != 4) response.Headers.ETag = revision;
            return Task.FromResult(response);
        });
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources/") };
        RemoteDevicePingSource source = new(client);
        CancellationToken token = TestContext.CancellationToken;
        Assert.IsNull(await source.ReadCatalogAsync(null, ApplyAsync, token));
        string? applied = await source.ReadCatalogAsync(null, ApplyAsync, token);
        Assert.AreEqual(revision.ToString(), applied);
        Assert.AreEqual(applied, await source.ReadCatalogAsync(applied, ApplyAsync, token));
        Assert.IsNull(await source.ReadCatalogAsync(applied, ApplyAsync, token));
        Assert.AreEqual(3, applications);

        async Task<bool> ApplyAsync(IAsyncEnumerable<PingDeviceSnapshot> items, CancellationToken cancellation)
        {
            applications++;
            List<Guid> ids = [];
            await foreach (PingDeviceSnapshot item in items.WithCancellation(cancellation)) ids.Add(item.Id);
            Assert.AreEqual(device.Id, Assert.ContainsSingle(ids));
            return applications > 1;
        }
    }

    [TestMethod]
    public async Task CatalogHttpDeadlineDoesNotCancelLocalApplication()
    {
        EntityTagHeaderValue revision = new("\"applied\"");
        PingDeviceSnapshot item = new(Guid.CreateVersion7(), new byte[8], ["router.example"]);
        Handler handler = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Headers = { ETag = revision },
            Content = JsonContent.Create(new[] { item })
        }));
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources/"), Timeout = TimeSpan.FromMilliseconds(250) };
        RemoteDevicePingSource source = new(client);
        string? applied = await source.ReadCatalogAsync(null, async (devices, token) =>
        {
            await foreach (PingDeviceSnapshot device in devices.WithCancellation(token))
            {
                await Task.Delay(client.Timeout + TimeSpan.FromMilliseconds(100), token);
                Assert.AreEqual(item.Id, device.Id);
            }
            return true;
        }, TestContext.CancellationToken);

        Assert.AreEqual(revision.ToString(), applied);
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 4)]
    public async Task VerifiesBatchInOrderAndFallsBackForPreviousResourcesVersion(bool legacy, int expectedCalls)
    {
        Guid id = Guid.CreateVersion7();
        byte[] version = new byte[8];
        PingTargetVerification[] targets = [new(id, version, "first.example"), new(id, version, "missing.example"), new(id, version, "last.example")];
        int calls = 0;
        Handler handler = new(async request =>
        {
            Interlocked.Increment(ref calls);
            if (request.RequestUri!.AbsolutePath == "/internal/v1/ping-targets/verify-batch")
            {
                PingTargetVerification[]? requested = await request.Content!.ReadFromJsonAsync<PingTargetVerification[]>(cancellationToken: TestContext.CancellationToken);
                Assert.IsNotNull(requested);
                Assert.AreSequenceEqual(targets.Select(target => target.Target), requested.Select(target => target.Target));
                return legacy ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { 2, 0 }) };
            }
            Assert.AreEqual("/internal/v1/ping-targets/verify?statusOnly=true", request.RequestUri.PathAndQuery);
            PingTargetVerification? target = await request.Content!.ReadFromJsonAsync<PingTargetVerification>(cancellationToken: TestContext.CancellationToken);
            Assert.IsNotNull(target);
            return new(target.Target == "missing.example" ? HttpStatusCode.NotFound : HttpStatusCode.NoContent);
        });
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources/") };
        RemoteDevicePingSource source = new(client);

        Assert.AreSequenceEqual(new[] { true, false, true }, await source.GetCurrentAsync(targets, TestContext.CancellationToken));
        Assert.AreEqual(expectedCalls, calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConcurrentChecksPreserveTargetResultsAndFallback(bool legacy)
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int batchCalls = 0;
        int singleTargets = 0;
        int batchedTargets = 0;
        using Handler handler = new(async request =>
        {
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (request.RequestUri!.AbsolutePath.EndsWith("/verify-batch", StringComparison.Ordinal))
            {
                PingTargetVerification[]? entries = await request.Content!.ReadFromJsonAsync<PingTargetVerification[]>(cancellationToken: TestContext.CancellationToken);
                Assert.IsNotNull(entries);
                Assert.IsTrue(entries.Length is >= 2 and <= PingTargetVerification.MaximumBatchSize);
                Interlocked.Increment(ref batchCalls);
                if (legacy) return new(HttpStatusCode.MethodNotAllowed);
                Interlocked.Add(ref batchedTargets, entries.Length);
                int[] valid = Enumerable.Range(0, entries.Length).Where(i => entries[i].Target == "current").ToArray();
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(valid) };
            }
            Assert.AreEqual("/internal/v1/ping-targets/verify?statusOnly=true", request.RequestUri.PathAndQuery);
            PingTargetVerification? entry = await request.Content!.ReadFromJsonAsync<PingTargetVerification>(cancellationToken: TestContext.CancellationToken);
            Assert.IsNotNull(entry);
            Interlocked.Increment(ref singleTargets);
            return new(entry.Target == "current" ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
        });
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources/") };
        // Both direct requests hold their slots until all other checks have joined.
        RemoteDevicePingSource source = new(client) { JoinMilliseconds = Timeout.Infinite };
        Guid device = Guid.CreateVersion7();
        CancellationToken token = TestContext.CancellationToken;
        bool[] expected = Enumerable.Range(0, 64).Select(i => i % 3 != 0).ToArray();
        Task<bool>[] checks = expected.Select(valid =>
            source.IsCurrentAsync(device, new byte[8], valid ? "current" : "obsolete", token)).ToArray();
        release.SetResult();
        Assert.AreSequenceEqual(expected, await Task.WhenAll(checks));
        Assert.AreEqual(8, batchCalls);
        Assert.AreEqual(expected.Length, singleTargets + batchedTargets);
        if (legacy) Assert.AreEqual(expected.Length, singleTargets);
    }

    [TestMethod]
    public async Task CancelledBatchCannotCancelOrAuthorizeOtherChecks()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Handler handler = new(async request =>
        {
            await release.Task.WaitAsync(TestContext.CancellationToken);
            if (request.RequestUri!.AbsolutePath.EndsWith("/verify-batch", StringComparison.Ordinal))
            {
                PingTargetVerification[]? entries = await request.Content!.ReadFromJsonAsync<PingTargetVerification[]>(cancellationToken: TestContext.CancellationToken);
                Assert.IsNotNull(entries);
                Assert.AreSequenceEqual(new byte[] { 1, 2 }, entries.Select(x => x.Version[0]));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { 1 }) };
            }
            return new(HttpStatusCode.NoContent);
        });
        using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources/") };
        RemoteDevicePingSource source = new(client) { JoinMilliseconds = Timeout.Infinite };
        using CancellationTokenSource cancelled = new();
        Guid id = Guid.CreateVersion7();
        CancellationToken token = TestContext.CancellationToken;
        Task<bool> Check(byte version, CancellationToken ct) =>
            source.IsCurrentAsync(id, [version, 0, 0, 0, 0, 0, 0, 0], "same.example", ct);
        Task<bool>[] direct = [Check(1, token), Check(2, token)];
        Task<bool>[] interrupted = [Check(3, cancelled.Token), Check(4, cancelled.Token)];
        Task<bool>[] other = [Check(1, token), Check(2, token)];
        cancelled.Cancel();
        release.SetResult();
        await Task.WhenAll(direct);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Task.WhenAll(interrupted));
        Assert.IsTrue(interrupted.All(check => check.IsCanceled));
        Assert.AreSequenceEqual(new[] { false, true }, await Task.WhenAll(other));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
