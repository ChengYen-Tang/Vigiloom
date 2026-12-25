using Vigiloom.HostMonitoring;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
public sealed class AgentRequestBodyTests(TestContext context)
{
    [TestMethod]
    [DataRow(100_000, 100_000)]
    [DataRow(100_000, 12)]
    [DataRow(100_000, -1)]
    [DataRow(12, 100_000)]
    [DataRow(131_072, 131_072)]
    [DataRow(131_073, 131_072)]
    [DataRow(12, 131_073)]
    public async Task SizeHintCannotBypassLimitOrExposeUnusedCapacity(int actual, int declared)
    {
        const int limit = 131_072;
        byte[] bytes = new byte[actual];
        Random.Shared.NextBytes(bytes);
        using MemoryStream stream = new(bytes);
        using AgentRequestBody body = new();
        bool accepted = await body.ReadAsync(stream, limit, declared < 0 ? null : declared, context.CancellationToken);
        Assert.AreEqual(actual <= limit && declared <= limit, accepted);
        if (accepted) Assert.IsTrue(body.Payload.Span.SequenceEqual(bytes));
        else Assert.IsTrue(body.Payload.IsEmpty);
    }

    [TestMethod]
    public async Task CancelledReadPublishesNoPartialPayload()
    {
        using MemoryStream stream = new(new byte[50_000]);
        using AgentRequestBody body = new();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () =>
            await body.ReadAsync(stream, 100_000, stream.Length, new CancellationToken(true)));
        Assert.IsTrue(body.Payload.IsEmpty);
    }
}
