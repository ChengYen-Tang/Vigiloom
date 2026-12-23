using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Exports;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Network;
using Vigiloom.Infrastructure.Clients.Resources;
using Vigiloom.Infrastructure.Clients.Network;
using Vigiloom.Infrastructure.Clients.Activity;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Clients.Applications;
using Vigiloom.Web.Exports;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class MonitoringExportTests(TestContext context)
{
    [TestMethod]
    public async Task CsvPreservesQuotedMultilineTextAndProtectsSpreadsheetCells()
    {
        using MemoryStream stream = new();
        await using (CsvWriter csv = new(stream))
            await csv.RowAsync(context.CancellationToken, "中文,\"標題\"\r\n第二行", "  =SUM(A1)", "@foo", "\ttext", -3.5, null);
        byte[] bytes = stream.ToArray();
        Assert.IsTrue(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.AreEqual("\"中文,\"\"標題\"\"\r\n第二行\",\"'  =SUM(A1)\",\"'@foo\",\"'\ttext\",\"-3.5\",\"\"\r\n",
            Encoding.UTF8.GetString(bytes.AsSpan(3)));
    }

    [TestMethod]
    public async Task DownloadUsesOnlyRedeemedScopeAndStreamsEveryPage()
    {
        CancellationToken token = context.CancellationToken;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ExportSelection file = new(ExportKind.Traces, Guid.CreateVersion7(), now.AddHours(-2), now);
        using WebApplicationFactory<Program> web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Hangfire:Enabled", "false");
            builder.UseSetting("Vigiloom:SelfTelemetry:Enabled", "false");
            builder.UseSetting("Services:Identity:Url", "http://identity.invalid");
            builder.UseSetting("Services:Operations:Url", "http://operations.invalid");
            builder.UseSetting("Services:Resources:Url", "http://resources.invalid");
            builder.UseSetting("Services:Network:Url", "http://network.invalid");
            builder.UseSetting("Services:Observability:Url", "http://observation.invalid");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient("export-grants").ConfigurePrimaryHttpMessageHandler(() => new ExportHandler(file));
                services.AddHttpClient<RemoteTimelineReader>().ConfigurePrimaryHttpMessageHandler(() => new ExportHandler(file));
                services.AddHttpClient<RemoteDeviceManagement>().ConfigurePrimaryHttpMessageHandler(() => new ExportHandler(file));
                services.AddHttpClient<RemotePingHistory>().ConfigurePrimaryHttpMessageHandler(() => new ExportHandler(file));
                services.AddHttpClient<ServiceQueries>().ConfigurePrimaryHttpMessageHandler(() => new ExportHandler(file));
            });
        });
        using HttpClient client = web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        const string path = "/api/v1/exports/download";
        using HttpResponseMessage denied = await client.PostAsJsonAsync(path, new ExportTicket("revoked"), token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        using HttpResponseMessage anonymous = await client.PostAsJsonAsync("/api/v1/exports", new MonitoringExport([file]), token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using HttpResponseMessage single = await client.PostAsJsonAsync(path, new { ticket = "single", resourceId = Guid.CreateVersion7() }, token);
        Assert.AreEqual(HttpStatusCode.OK, single.StatusCode);
        Assert.AreEqual("text/csv", single.Content.Headers.ContentType?.MediaType);
        byte[] csv = await single.Content.ReadAsByteArrayAsync(token);
        Assert.IsTrue(csv.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        string text = Encoding.UTF8.GetString(csv);
        Assert.Contains("StartedAtUtc", text);
        Assert.Contains("第一頁", text);
        Assert.Contains("第二頁", text);
        using HttpResponseMessage ping = await client.PostAsJsonAsync(path, new ExportTicket("ping"), token);
        string[] pingRows = (await ping.Content.ReadAsStringAsync(token)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.HasCount(2, pingRows);
        Assert.StartsWith("\"Bucket\"", pingRows[1]);
        Assert.HasCount(pingRows[0].Split(',').Length, pingRows[1].Split(','));
        using HttpResponseMessage multi = await client.PostAsJsonAsync(path, new ExportTicket("multi"), token);
        Assert.AreEqual("application/zip", multi.Content.Headers.ContentType?.MediaType);
        await using Stream body = await multi.Content.ReadAsStreamAsync(token);
        using ZipArchive archive = new(body, ZipArchiveMode.Read);
        Assert.HasCount(2, archive.Entries);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            await using Stream stream = await entry.OpenAsync(token);
            using MemoryStream content = new();
            await stream.CopyToAsync(content, token);
            Assert.AreSequenceEqual(csv, content.ToArray());
        }
    }

    private sealed class ExportHandler(ExportSelection file) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.IsNull(request.Headers.Authorization);
            if (request.RequestUri!.AbsolutePath == "/internal/identity/mcp-exports/redeem")
            {
                ExportTicket? input = await request.Content!.ReadFromJsonAsync<ExportTicket>(cancellationToken: token);
                if (input?.Ticket == "ping")
                {
                    DateTimeOffset start = new(file.From.UtcDateTime.Date, TimeSpan.Zero);
                    ExportSelection ping = new(ExportKind.Ping, file.ResourceId, start, start.AddHours(1), Location: "central");
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ExportGrant(Guid.CreateVersion7(), new([ping]))) };
                }
                if (input?.Ticket is not ("single" or "multi")) return new(HttpStatusCode.Unauthorized);
                ExportGrant grant = new(Guid.CreateVersion7(), new(input.Ticket == "multi" ? [file, file] : [file]));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(grant) };
            }
            if (request.RequestUri.AbsolutePath == "/internal/v1/audit/event-access")
            {
                OperationAudit audit = (await request.Content!.ReadFromJsonAsync<OperationAudit>(cancellationToken: token))!;
                EventEvidenceAccessed access = (EventEvidenceAccessed)audit.Details;
                Assert.IsTrue(OperationAuditValidation.IsValid(access));
                Assert.AreEqual(file.ResourceId, access.EvidenceId);
                return new(HttpStatusCode.NoContent);
            }
            if (request.RequestUri.AbsolutePath == $"/internal/v1/device-management/{file.ResourceId:D}")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceDetails(file.ResourceId, "device", "host", [], false, true, false, file.From, file.Until, "v")) };
            if (request.RequestUri.AbsolutePath == "/internal/v1/ping/history")
            {
                PingHistoryBucket bucket = new(file.From, 5, 5, 0, 0, 0, 0, 0, 0, 2, 1, 3, false, file.Until);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PingHistoryPage([], false, [], 1, 50, 0, [bucket], false, file.Until)) };
            }
            Assert.AreEqual($"/internal/v1/services/{file.ResourceId:D}/traces", request.RequestUri.AbsolutePath);
            bool first = request.RequestUri.Query.Contains("page=1", StringComparison.Ordinal);
            ServiceTraceEvidence row = new(file.From, file.Until, file.Until, null, first ? "第一頁" : "第二頁", "ok", "trace", "span", null);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ServiceEvidencePage<ServiceTraceEvidence>([row], first, false)) };
        }
    }
}
