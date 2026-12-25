using System.Net;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using SharpCompress.Compressors.ZStandard;

namespace Vigiloom.Security.Application.Vulnerabilities.Fedora;

internal sealed class FedoraFeed(HttpClient client)
{
    internal async Task<FedoraCatalog> DownloadAsync(FedoraTarget target, int maxBytes, int maxRecords, CancellationToken token)
    {
        try { return await ReadAsync(false); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return await ReadAsync(true);
        }

        async Task<FedoraCatalog> ReadAsync(bool archived)
        {
            string root = archived ? "https://archives.fedoraproject.org/pub/archive" : "https://dl.fedoraproject.org/pub";
            Uri directory = new($"{root}/fedora/linux/updates/{target.Release}/Everything/{target.Arch}/repodata/");
            byte[] metadata = await new VendorSnapshotClient(client, new(directory, "repomd.xml")).FetchAsync(256 * 1024, token);
            using MemoryStream stream = new(metadata, false);
            using XmlReader xml = XmlReader.Create(stream, new() { XmlResolver = null, DtdProcessing = DtdProcessing.Prohibit });
            XNamespace ns = "http://linux.duke.edu/metadata/repo";
            XElement[] entries = XElement.Load(xml).Elements(ns + "data").Where(x => (string?)x.Attribute("type") == "updateinfo").ToArray();
            if (entries is not [XElement entry] || entry.Element(ns + "checksum") is not { Value: { Length: 64 } hash } checksum ||
                (string?)checksum.Attribute("type") != "sha256" || !hash.All(char.IsAsciiHexDigit) ||
                (string?)entry.Element(ns + "location")?.Attribute("href") != $"repodata/{hash}-updateinfo.xml.zst")
                throw new InvalidDataException("Unexpected Fedora updateinfo manifest.");
            byte[] data = await new VendorSnapshotClient(client, new(directory, $"{hash}-updateinfo.xml.zst")).FetchAsync(maxBytes, token);
            if (!Convert.ToHexStringLower(SHA256.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Fedora updateinfo digest mismatch.");
            using MemoryStream raw = new(data, false);
            using DecompressionStream decoded = new(raw);
            return FedoraReader.Read(decoded, target, archived, maxRecords, token);
        }
    }
}
