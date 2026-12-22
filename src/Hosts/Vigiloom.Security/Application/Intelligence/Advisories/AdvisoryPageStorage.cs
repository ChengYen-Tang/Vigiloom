using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Security.Application.Intelligence.Advisories;

internal static class AdvisoryPageStorage
{
    internal static byte[] Encode(byte[] payload) => GzipPayload.Encode(payload);
    internal static byte[] Decode(byte[] payload) => GzipPayload.Decode(payload, AdvisoryClient.MaximumPageBytes);
}
