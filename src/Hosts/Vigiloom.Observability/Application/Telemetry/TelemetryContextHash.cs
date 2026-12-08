using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Vigiloom.Observability.Application.Telemetry;

internal static class TelemetryContextHash
{
    internal static byte[] Compute(byte[] resource, byte[] scope, string resourceSchema, string scopeSchema, byte[]? metric = null)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (byte[]? value in new[] { resource, scope, metric ?? [], Encoding.UTF8.GetBytes(resourceSchema), Encoding.UTF8.GetBytes(scopeSchema) })
        {
            BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
            hash.AppendData(length);
            hash.AppendData(value);
        }
        return hash.GetHashAndReset();
    }
}
