using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
public sealed class GzipPayloadTests
{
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
