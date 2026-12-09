using System.IO.Compression;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Telemetry;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class OtlpBodyReaderTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadsProtobufWithAndWithoutGzip(bool gzip)
    {
        ExportLogsServiceRequest original = new();
        original.ResourceLogs.Add(new ResourceLogs());
        byte[] bytes = original.ToByteArray();
        HttpRequest request = Request(gzip ? Compress(bytes) : bytes, gzip);
        OtlpBody<ExportLogsServiceRequest> result = await OtlpBodyReader.ReadAsync(request, ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Success, result.Status);
        Assert.AreEqual(original, result.Message);
    }

    [TestMethod]
    public async Task RejectsMalformedAndTruncatedInput()
    {
        OtlpBody<ExportLogsServiceRequest> malformed = await OtlpBodyReader.ReadAsync(Request([0x0a, 0xff], false), ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Invalid, malformed.Status);
        byte[] gzip = Compress([0x0a, 0x00]);
        OtlpBody<ExportLogsServiceRequest> truncated = await OtlpBodyReader.ReadAsync(Request(gzip[..^4], true), ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Invalid, truncated.Status);
    }

    [TestMethod]
    public async Task BoundsWireAndDecompressedBodies()
    {
        byte[] large = new byte[OtlpBodyReader.MaximumBytes + 1];
        OtlpBody<ExportLogsServiceRequest> wire = await OtlpBodyReader.ReadAsync(Request(large, false), ExportLogsServiceRequest.Parser, CancellationToken.None);
        OtlpBody<ExportLogsServiceRequest> decoded = await OtlpBodyReader.ReadAsync(Request(Compress(large), true), ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.TooLarge, wire.Status);
        Assert.AreEqual(OtlpBodyStatus.TooLarge, decoded.Status);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PreservesExactLimitBodyAcrossBufferGrowth(bool gzip)
    {
        // An opaque field allows the exact wire size without exceeding the protobuf object budget.
        byte[] payload = new byte[OtlpBodyReader.MaximumBytes];
        int length = payload.Length - 5;
        CodedOutputStream header = new(payload);
        header.WriteTag(9, WireFormat.WireType.LengthDelimited);
        header.WriteLength(length);
        header.Flush();
        Assert.AreEqual(5L, header.Position);
        payload[^1] = 0xff;

        HttpRequest request = Request(gzip ? Compress(payload) : payload, gzip);
        OtlpBody<ExportLogsServiceRequest> result = await OtlpBodyReader.ReadAsync(request, ExportLogsServiceRequest.Parser, CancellationToken.None);

        Assert.AreEqual(OtlpBodyStatus.Success, result.Status);
        Assert.IsNotNull(result.Message);
        Assert.AreSequenceEqual(payload, result.Message.ToByteArray());
    }

    [TestMethod]
    public async Task RejectsChecksumAndUnsupportedEncodings()
    {
        byte[]? corrupt = Compress([0x0a, 0x00]);
        corrupt[^8] ^= 0x01;
        OtlpBody<ExportLogsServiceRequest> checksum = await OtlpBodyReader.ReadAsync(Request(corrupt, true), ExportLogsServiceRequest.Parser, CancellationToken.None);
        HttpRequest? unsupportedRequest = Request([], false);
        unsupportedRequest.Headers.ContentEncoding = "br";
        OtlpBody<ExportLogsServiceRequest> unsupported = await OtlpBodyReader.ReadAsync(unsupportedRequest, ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Invalid, checksum.Status);
        Assert.AreEqual(OtlpBodyStatus.UnsupportedEncoding, unsupported.Status);
    }

    [TestMethod]
    public async Task PropagatesCancellation()
    {
        using CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            OtlpBodyReader.ReadAsync(Request([1], false), ExportLogsServiceRequest.Parser, cancellation.Token));
    }

    [TestMethod]
    public async Task RejectsObjectExpansionBeforeParsing()
    {
        // Two bytes per empty ResourceLogs would otherwise expand into 100,001 objects.
        byte[]? payload = new byte[200_002];
        for (int i = 0; i < payload.Length; i += 2) payload[i] = 0x0a;
        OtlpBody<ExportLogsServiceRequest> result = await OtlpBodyReader.ReadAsync(Request(payload, false), ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Invalid, result.Status);
    }

    [TestMethod]
    public async Task PreservesUnknownProtobufFields()
    {
        // Unknown field 9, length-delimited: arbitrary data is not another protobuf message.
        OtlpBody<ExportLogsServiceRequest>? result = await OtlpBodyReader.ReadAsync(Request([0x4a, 0x02, 0xff, 0xff], false), ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Success, result.Status);
        Assert.AreSequenceEqual(new byte[] { 0x4a, 0x02, 0xff, 0xff }, result.Message!.ToByteArray());
    }

    [TestMethod]
    public async Task AllowsPackedHistogramValuesAndBoundsNestedAttributes()
    {
        HistogramDataPoint point = new() { BucketCounts = { 1, 2, 3 }, ExplicitBounds = { 0.5, 1.5 } };
        Metric metric = new() { Name = "histogram", Histogram = new Histogram { DataPoints = { point } } };
        ExportMetricsServiceRequest metrics = new()
        { ResourceMetrics = { new ResourceMetrics
            { ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } } };
        OtlpBody<ExportMetricsServiceRequest> result = await OtlpBodyReader.ReadAsync(Request(metrics.ToByteArray(), false), ExportMetricsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Success, result.Status);
        Assert.AreEqual(metrics, result.Message);

        static ExportLogsServiceRequest Nested(int depth)
        {
            AnyValue? value = new() { StringValue = "leaf" };
            for (int i = 0; i < depth; i++) value = new AnyValue { ArrayValue = new ArrayValue { Values = { value } } };
            return new ExportLogsServiceRequest { ResourceLogs = { new ResourceLogs { Resource = new Resource
                { Attributes = { new KeyValue { Key = "nested", Value = value } } } } } };
        }
        OtlpBody<ExportLogsServiceRequest> shallow = await OtlpBodyReader.ReadAsync(Request(Nested(5).ToByteArray(), false), ExportLogsServiceRequest.Parser, CancellationToken.None);
        OtlpBody<ExportLogsServiceRequest> deep = await OtlpBodyReader.ReadAsync(Request(Nested(20).ToByteArray(), false), ExportLogsServiceRequest.Parser, CancellationToken.None);
        Assert.AreEqual(OtlpBodyStatus.Success, shallow.Status);
        Assert.AreEqual(OtlpBodyStatus.Invalid, deep.Status);
    }

    private static HttpRequest Request(byte[] bytes, bool gzip)
    {
        HttpRequest? request = new DefaultHttpContext().Request;
        request.Body = new MemoryStream(bytes);
        if (gzip) request.Headers.ContentEncoding = "gzip";
        return request;
    }

    private static byte[] Compress(byte[] bytes)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bytes);
        return output.ToArray();
    }
}
