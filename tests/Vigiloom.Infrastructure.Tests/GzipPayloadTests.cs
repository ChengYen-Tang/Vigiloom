using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
public sealed class GzipPayloadTests
{
    [TestMethod]
    [DataRow(8191)]
    [DataRow(8192)]
    [DataRow(8193)]
    [DataRow(4 * 1024 * 1024)]
    public void DecodePreservesBlockOrderAndEnforcesExactLimit(int length)
    {
        byte[] input = new byte[length];
        for (int index = 0; index < length; index++)
            input[index] = (byte)(index % 251);
        byte[] stored = GzipPayload.Encode(input);
        Assert.AreNotSame(input, stored);
        Assert.ThrowsExactly<InvalidDataException>(() => GzipPayload.Decode(stored, length - 1));
        Assert.IsTrue(input.AsSpan().SequenceEqual(GzipPayload.Decode(stored, length)));
    }

    [TestMethod]
    public void DecodeCountsAllMembersAndReleasesBlocksOnCorruption()
    {
        byte[] first = new byte[8191];
        byte[] second = new byte[1000];
        second.AsSpan().Fill(42);
        byte[] stored = [.. GzipPayload.Encode(first), .. GzipPayload.Encode(second)];
        int length = first.Length + second.Length;
        Assert.ThrowsExactly<InvalidDataException>(() => GzipPayload.Decode(stored, length - 1));
        stored[^8] ^= 1;
        Assert.ThrowsExactly<InvalidDataException>(() => GzipPayload.Decode(stored, length));
        stored[^8] ^= 1;
        Assert.AreSequenceEqual<byte>([.. first, .. second], GzipPayload.Decode(stored, length));
    }

    [TestMethod]
    public void ConcurrentDecodesKeepOutputIndependentAfterLimitFailures()
    {
        byte[][] inputs = new byte[32][];
        byte[][] outputs = new byte[inputs.Length][];
        Parallel.For(0, inputs.Length, index =>
        {
            byte[] data = new byte[8192 * (1 + index % 3) + index];
            data.AsSpan().Fill((byte)index);
            inputs[index] = data;
            byte[] stored = GzipPayload.Encode(data);
            Assert.IsLessThan(data.Length, stored.Length);
            Assert.ThrowsExactly<InvalidDataException>(() => GzipPayload.Decode(stored, data.Length - 1));
            outputs[index] = GzipPayload.Decode(stored, data.Length);
        });
        for (int index = 0; index < inputs.Length; index++)
            Assert.AreSequenceEqual(inputs[index], outputs[index]);
    }

    [TestMethod]
    public void PlainBytesPassThrough()
    {
        byte[] bytes = [1, 2, 3];
        Assert.AreSame(bytes, GzipPayload.Decode(bytes, bytes.Length));
    }
}
