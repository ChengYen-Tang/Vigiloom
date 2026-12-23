using System.Security.Cryptography;
using System.Text;

namespace Vigiloom.Operations.Domain.Logs;

/// <summary>Internal dictionary entry, shared by matching Windows event layouts.</summary>
public sealed class EventLayout
{
    public long RowId { get; private set; }
    public required string Digest { get; init; }
    public required string Pattern { get; init; }

    public static string Fingerprint(string pattern) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pattern)));
}
