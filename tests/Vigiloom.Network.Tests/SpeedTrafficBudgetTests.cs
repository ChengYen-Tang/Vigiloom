using Vigiloom.Network.Application.SpeedTests;

namespace Vigiloom.Network.Tests;

[TestClass]
public sealed class SpeedTrafficBudgetTests
{
    [TestMethod]
    public async Task Content_SeparatesReceivedAndSentWhileSharingTheLimit()
    {
        SpeedTrafficBudget budget = new(100, () => Assert.Fail("The budget should not be exhausted."), CancellationToken.None);
        using SpeedBudgetContent sent = new(new ByteArrayContent(new byte[3]), budget, TrafficDirection.Sent);
        using SpeedBudgetContent bufferedResponse = new(new ByteArrayContent(new byte[4]), budget, TrafficDirection.Received);
        using SpeedBudgetContent streamedResponse = new(new ByteArrayContent(new byte[3]), budget, TrafficDirection.Received);
        await sent.CopyToAsync(Stream.Null, TestContext.CancellationToken);
        await bufferedResponse.CopyToAsync(Stream.Null, TestContext.CancellationToken);
        await using Stream responseStream = await streamedResponse.ReadAsStreamAsync(TestContext.CancellationToken);
        byte[] buffer = new byte[3];
        Assert.AreEqual(3, await responseStream.ReadAsync(buffer, TestContext.CancellationToken));
        Assert.AreEqual(3L, budget.BytesSent);
        Assert.AreEqual(7L, budget.BytesReceived);
        Assert.AreEqual(10L, budget.BytesTransferred);
    }
    public TestContext TestContext { get; set; } = null!;
    [TestMethod]
    public async Task OutstandingReservations_DoNotPrematurelyExhaustBudget()
    {
        using CancellationTokenSource stop = new();
        SpeedTrafficBudget budget = new(10, stop.Cancel, stop.Token);
        int first = await budget.ReserveAsync(10, stop.Token);
        Task<int> waiting = budget.ReserveAsync(1, stop.Token).AsTask();
        Assert.IsFalse(waiting.IsCompleted);
        Assert.IsFalse(budget.Reached);

        budget.Complete(first, 4);
        int second = await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);
        Assert.AreEqual(1, second);
        budget.Complete(second, 1);
        Assert.AreEqual(5L, budget.BytesTransferred);
        Assert.IsFalse(budget.Reached);
        Assert.IsFalse(stop.IsCancellationRequested);
    }

    [TestMethod]
    public async Task WaitingReservation_StopsWhenOperationIsCancelled()
    {
        using CancellationTokenSource stop = new();
        SpeedTrafficBudget budget = new(10, stop.Cancel, stop.Token);
        int first = await budget.ReserveAsync(10, stop.Token);
        Task<int> waiting = budget.ReserveAsync(1, stop.Token).AsTask();
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken));
        budget.Complete(first, 0);
        Assert.AreEqual(0L, budget.BytesTransferred);
        Assert.IsFalse(budget.Reached);
    }

    [TestMethod]
    public async Task CancelledCaller_DoesNotPoisonLaterReservations()
    {
        using CancellationTokenSource stop = new();
        using CancellationTokenSource caller = new();
        SpeedTrafficBudget budget = new(10, stop.Cancel, stop.Token);
        int first = await budget.ReserveAsync(10, stop.Token);
        Task<int> waiting = budget.ReserveAsync(1, caller.Token).AsTask();
        await caller.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken));
        budget.Complete(first, 4);

        int next = await budget.ReserveAsync(6, stop.Token);
        Assert.AreEqual(6, next);
        budget.Complete(next, 6);
        Assert.AreEqual(10L, budget.BytesTransferred);
        Assert.IsTrue(budget.Reached);
    }

    [TestMethod]
    public async Task RefundedReservation_WakesMultipleConcurrentWaiters()
    {
        using CancellationTokenSource stop = new();
        SpeedTrafficBudget budget = new(10, stop.Cancel, stop.Token);
        int first = await budget.ReserveAsync(10, stop.Token);
        Task<int> left = budget.ReserveAsync(4, stop.Token).AsTask();
        Task<int> right = budget.ReserveAsync(4, stop.Token).AsTask();
        Assert.IsFalse(left.IsCompleted);
        Assert.IsFalse(right.IsCompleted);

        budget.Complete(first, 4);
        int[] allocations = await Task.WhenAll(left, right).WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);
        Assert.AreEqual(6, allocations.Sum());
        foreach (int allocation in allocations) budget.Complete(allocation, allocation);
        Assert.AreEqual(10L, budget.BytesTransferred);
        Assert.IsTrue(budget.Reached);
    }

    [TestMethod]
    public async Task PartialWrite_WaitsForUnusedReservationInsteadOfAborting()
    {
        using CancellationTokenSource stop = new();
        SpeedTrafficBudget budget = new(10, stop.Cancel, stop.Token);
        int held = await budget.ReserveAsync(9, stop.Token);
        using MemoryStream destination = new();
        using SpeedBudgetStream stream = new(destination, budget, TrafficDirection.Sent, leaveOpen: true);

        Task writing = stream.WriteAsync(new byte[] { 1, 2, 3, 4, 5 }, stop.Token).AsTask();
        Assert.IsFalse(writing.IsCompleted, "The remaining bytes should wait for the outstanding reservation.");
        Assert.AreEqual(1L, destination.Length);
        budget.Complete(held, 0);
        await writing.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, destination.ToArray());
        Assert.AreEqual(5L, budget.BytesTransferred);
        Assert.IsFalse(budget.Reached);
    }

    [TestMethod]
    public async Task FailedWrite_ReturnsReservationAndWakesWaiter()
    {
        using CancellationTokenSource stop = new();
        SpeedTrafficBudget budget = new(10, stop.Cancel, stop.Token);
        using FailingWriteStream destination = new();
        using SpeedBudgetStream stream = new(destination, budget, TrafficDirection.Sent, leaveOpen: true);
        Task writing = stream.WriteAsync(new byte[10], stop.Token).AsTask();
        await destination.Started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);
        Task<int> waiting = budget.ReserveAsync(3, stop.Token).AsTask();
        Assert.IsFalse(waiting.IsCompleted);

        destination.Release.TrySetResult();
        await Assert.ThrowsAsync<IOException>(async () => await writing.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken));
        int reservation = await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken);
        Assert.AreEqual(3, reservation);
        budget.Complete(reservation, 0);
        Assert.AreEqual(0L, budget.BytesTransferred);
        Assert.IsFalse(budget.Reached);
    }

    private sealed class FailingWriteStream : Stream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            throw new IOException("Simulated transport failure");
        }
    }

    [TestMethod]
    public async Task ActualTransferredBytes_ExhaustBudgetAndStopOtherWaiters()
    {
        using CancellationTokenSource stop = new();
        SpeedTrafficBudget budget = new(10, stop.Cancel, stop.Token);
        int first = await budget.ReserveAsync(10, stop.Token);
        Task<int> waiting = budget.ReserveAsync(1, stop.Token).AsTask();
        budget.Complete(first, 10);
        Exception error = await Assert.ThrowsAsync<Exception>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken));
        Assert.IsTrue(error is OperationCanceledException or IOException);
        Assert.AreEqual(10L, budget.BytesTransferred);
        Assert.IsTrue(budget.Reached);
        Assert.IsTrue(stop.IsCancellationRequested);
    }
}
