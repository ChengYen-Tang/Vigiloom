using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Vigiloom.Security.Application.Intelligence;

/// <summary>Retrieves a bounded snapshot from the official KEV feed.</summary>
internal sealed class KevCatalogClient(HttpClient client)
{
    private static readonly Uri Feed = new("https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json");

    internal async Task<KevDownload> FetchAsync(string? etag, DateTimeOffset? modifiedAt, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        using HttpRequestMessage request = new(HttpMethod.Get, Feed);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (etag is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        if (modifiedAt is not null) request.Headers.IfModifiedSince = modifiedAt;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            if (etag is null && modifiedAt is null) throw new InvalidDataException("Unexpected unconditional KEV not-modified response.");
            return new(null, null, response.Headers.ETag?.ToString() ?? etag, response.Content.Headers.LastModified ?? modifiedAt);
        }
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("Unexpected KEV response status.");
        byte[] bytes = await BoundedHttpBody.ReadAsync(response.Content, maxBytes, timeout.Token);
        return new(bytes, SHA256.HashData(bytes), response.Headers.ETag?.ToString(), response.Content.Headers.LastModified);
    }
}

internal sealed record KevDownload(byte[]? Content, byte[]? Digest, string? ETag, DateTimeOffset? LastModified);
