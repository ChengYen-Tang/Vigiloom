using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Network.Application;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Tests;

[TestClass]
public sealed class PublicPingReadTests(TestContext context)
{
    [TestMethod]
    public async Task Overlap_ChecksBothPolicies_DeduplicatesAndNeverReusesResults()
    {
        using Fixture fixture = new(context.CancellationToken);
        Task blockers = fixture.OccupySlots(context.CancellationToken);
        Guid id = Guid.CreateVersion7();
        Task<PublicDevice?> first = fixture.Read(id, context.CancellationToken);
        Task<PublicDevice?> duplicate = fixture.Read(id, context.CancellationToken);
        Task<PublicDevice?> withdrawn = fixture.Read(fixture.Withdrawn, context.CancellationToken);
        Task<PublicDevice?> changed = fixture.Read(fixture.Changed, context.CancellationToken);
        fixture.Unblock();
        await blockers;
        Assert.AreEqual(id, (await first)?.Id);
        Assert.AreEqual(await first, await duplicate);
        Assert.IsNull(await withdrawn);
        Assert.IsNull(await changed);
        Assert.HasCount(2, fixture.Batches);
        foreach (Guid[] batch in fixture.Batches)
            Assert.AreEquivalent(new[] { id, fixture.Withdrawn, fixture.Changed }, batch);
        // Direct reads return 404. The same ID must be checked again.
        Assert.IsNull(await fixture.Read(id, context.CancellationToken));
    }

    [TestMethod]
    public async Task FullBatch_SealsBeforeTheNextRequest()
    {
        using Fixture fixture = new(context.CancellationToken);
        Task blockers = fixture.OccupySlots(context.CancellationToken);
        Guid[] ids = Enumerable.Range(0, 52).Select(_ => Guid.CreateVersion7()).ToArray();
        Task<PublicDevice?>[] results = ids.Select(id => fixture.Read(id, context.CancellationToken)).ToArray();
        fixture.Unblock();
        await blockers;
        PublicDevice?[] devices = await Task.WhenAll(results);
        Assert.AreSequenceEqual(ids, devices.Select(device => device!.Id).ToArray());
        Assert.AreSequenceEqual(new[] { 2, 2, 50, 50 }, fixture.Batches.Select(batch => batch.Length).Order().ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Disconnect_CancelsSharedReadOnlyWhenEveryoneLeaves(bool everyone)
    {
        using Fixture fixture = new(context.CancellationToken) { Pause = true };
        Task blockers = fixture.OccupySlots(context.CancellationToken);
        using CancellationTokenSource first = new();
        using CancellationTokenSource second = new();
        Guid other = Guid.CreateVersion7();
        Task<PublicDevice?> leader = fixture.Read(Guid.CreateVersion7(), first.Token);
        Task<PublicDevice?> follower = fixture.Read(other, second.Token);
        fixture.Unblock();
        await blockers;
        await fixture.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), context.CancellationToken);
        await first.CancelAsync();
        if (everyone)
        {
            await second.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => follower);
            await Assert.ThrowsAsync<OperationCanceledException>(() => leader.WaitAsync(TimeSpan.FromSeconds(5), context.CancellationToken));
        }
        else
        {
            fixture.Continue.SetResult();
            Assert.AreEqual(other, (await follower)?.Id);
            await Assert.ThrowsAsync<OperationCanceledException>(() => leader);
        }
    }

    [TestMethod]
    public async Task Failure_UnblocksBothCallersAndReleasesSlot()
    {
        using Fixture fixture = new(context.CancellationToken) { Fail = true };
        Task blockers = fixture.OccupySlots(context.CancellationToken);
        Task<PublicDevice?> first = fixture.Read(Guid.CreateVersion7(), context.CancellationToken);
        Task<PublicDevice?> second = fixture.Read(Guid.CreateVersion7(), context.CancellationToken);
        fixture.Unblock();
        await blockers;
        await Assert.ThrowsAsync<HttpRequestException>(() => first);
        await Assert.ThrowsAsync<HttpRequestException>(() => second);
        Assert.IsNull(await fixture.Read(Guid.CreateVersion7(), context.CancellationToken));
    }

    // Policies disable probing so an unexpected SQL call would fail this test.
    private sealed class Fixture : HttpMessageHandler
    {
        private readonly TaskCompletionSource unblock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HttpClient client;
        private readonly PublicPing reader;
        private readonly PublicPingReads reads;
        public Guid Withdrawn { get; } = Guid.CreateVersion7();
        public Guid Changed { get; } = Guid.CreateVersion7();
        public System.Collections.Concurrent.ConcurrentQueue<Guid[]> Batches { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Pause { get; init; }
        public bool Fail { get; init; }

        public Fixture(CancellationToken token)
        {
            reads = new(token, joinMilliseconds: 10000);
            client = new(this, disposeHandler: false) { BaseAddress = new Uri("http://resources/") };
            PooledDbContextFactory<NetworkDbContext> db = new(new DbContextOptionsBuilder<NetworkDbContext>().Options);
            reader = new(client, new PingStore(db, new RemoteDevicePingSource(client), TimeProvider.System), db);
        }

        public Task<PublicDevice?> Read(Guid id, CancellationToken token) => reads.ReadAsync(id, reader, token);
        public Task OccupySlots(CancellationToken token) =>
            Task.WhenAll(Enumerable.Range(0, PublicPingReads.DirectReads).Select(_ => Read(Guid.CreateVersion7(), token)));
        public void Unblock() => unblock.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                await unblock.Task.WaitAsync(cancellationToken);
                return new(HttpStatusCode.NotFound);
            }
            Guid[] ids = (await request.Content!.ReadFromJsonAsync<Guid[]>(cancellationToken))!;
            Batches.Enqueue(ids);
            Entered.TrySetResult();
            if (Pause) await Continue.Task.WaitAsync(cancellationToken);
            if (Fail) return new(HttpStatusCode.ServiceUnavailable);
            bool recheck = Batches.Count == 2;
            PublishedDevicePolicy[] policies = ids.Reverse().Where(id => !recheck || id != Withdrawn)
                .Select(id => new PublishedDevicePolicy(id, recheck && id == Changed ? "Changed" : "Test",
                    "example.org", false, null, "AQ==")).ToArray();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(policies) };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Unblock();
                Continue.TrySetResult();
                client.Dispose();
                reads.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
