extern alias ObservabilityHost;
extern alias ResourcesHost;
extern alias OperationsHost;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Testing.SqlServer;
using ObservabilityHost::Vigiloom.Observability.Application;
using ObservabilityHost::Vigiloom.Observability.Domain;
using ObservabilityHost::Vigiloom.Observability.Persistence;
using OperationsHost::Vigiloom.Operations.Persistence;
using ResourcesHost::Vigiloom.Resources.Domain;
using ResourcesHost::Vigiloom.Resources.Persistence;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[TestCategory("Docker")]
public sealed class CollectorInteropTests(TestContext context)
{
    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public async Task CollectorSeparatesSourcesAndDeliversHttpAndGrpcLogs()
    {
        if (Environment.GetEnvironmentVariable("VIGILOOM_COLLECTOR_INTEGRATION") != "1")
            Assert.Inconclusive("Set VIGILOOM_COLLECTOR_INTEGRATION=1 to run the Docker Collector integration test.");
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (resourceDb, outer) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (observationDb, middle) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationDb, token) =>
        {
            string name = "vigiloom-collector-test-" + Guid.CreateVersion7().ToString("N");
            string directory = Path.Combine(AppContext.BaseDirectory, name);
            Directory.CreateDirectory(directory);
            try
            {
                using RSA key = RSA.Create(2048);
                CertificateRequest request = new("CN=Vigiloom Collector Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                SubjectAlternativeNameBuilder san = new(); san.AddDnsName("localhost"); san.AddDnsName("host.docker.internal");
                request.CertificateExtensions.Add(san.Build());
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, true));
                using X509Certificate2 issuedCertificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
                using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(issuedCertificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
                await File.WriteAllTextAsync(Path.Combine(directory, "collector.crt"), certificate.ExportCertificatePem(), token);
                await File.WriteAllTextAsync(Path.Combine(directory, "collector.key"), key.ExportPkcs8PrivateKeyPem(), token);
                await File.WriteAllTextAsync(Path.Combine(directory, "platform-ca.crt"), certificate.ExportCertificatePem(), token);
                using WebApplicationFactory<ResourcesHost::Program> resources = new WebApplicationFactory<ResourcesHost::Program>().WithWebHostBuilder(web =>
                {
                    web.UseUrls("http://127.0.0.1:0");
                    web.UseSetting("ConnectionStrings:Resources", resourceDb.ConnectionString);
                    web.UseSetting("Services:Observability:Url", "http://127.0.0.1:1");
                    web.ConfigureTestServices(services =>
                    {
                        RemoveWorkers(services);
                        services.AddHttpClient("ObservationSourceVerifier").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                        {
                            ServerCertificateCustomValidationCallback = (_, peer, _, errors) => peer is not null &&
                                (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) == 0 &&
                                peer.RawData.AsSpan().SequenceEqual(certificate.RawData)
                        });
                    });
                });
                resources.UseKestrel(0);
                using HttpClient resourceClient = resources.CreateClient();
                IDbContextFactory<ResourcesDbContext> resourceContexts = resources.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                await MigrateSchedulingAsync(resourceDb.ConnectionString, token);
                string resourceAddress = resources.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using WebApplicationFactory<OperationsHost::Program> operations = new WebApplicationFactory<OperationsHost::Program>().WithWebHostBuilder(web =>
                {
                    web.UseUrls("http://127.0.0.1:0");
                    web.UseSetting("ConnectionStrings:Operations", operationDb.ConnectionString);
                    web.UseSetting("Hangfire:Enabled", "false");
                    web.UseSetting("Temporal:EnableOperationsWorker", "false");
                    web.ConfigureTestServices(RemoveWorkers);
                });
                operations.UseKestrel(0);
                using HttpClient operationsClient = operations.CreateClient();
                IDbContextFactory<CentralLogsDbContext> logs = operations.Services.GetRequiredService<IDbContextFactory<CentralLogsDbContext>>();
                await using (OperationsDbContext db = await operations.Services.GetRequiredService<IDbContextFactory<OperationsDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                await using (CentralLogsDbContext db = await logs.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                await using (LogAdmissionDbContext db = await operations.Services.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                await MigrateSchedulingAsync(operationDb.ConnectionString, token);
                string operationsAddress = operations.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using WebApplicationFactory<ObservabilityHost::Program> observation = new WebApplicationFactory<ObservabilityHost::Program>().WithWebHostBuilder(web =>
                {
                    web.UseSetting("ConnectionStrings:Observability", observationDb.ConnectionString);
                    web.UseSetting("Services:Resources:Url", resourceAddress);
                    web.UseSetting("Services:Operations:Url", operationsAddress);
                    web.UseSetting("Hangfire:Enabled", "false");
                    web.ConfigureKestrel(options => options.Listen(IPAddress.Any, 0, listen => listen.UseHttps(certificate)));
                    web.ConfigureTestServices(RemoveWorkers);
                });
                observation.UseKestrel(0);
                using HttpClient observationClient = observation.CreateClient();
                IDbContextFactory<ServiceObservabilityDbContext> observations = observation.Services.GetRequiredService<IDbContextFactory<ServiceObservabilityDbContext>>();
                await using (ServiceObservabilityDbContext db = await observations.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                await using (LogAdmissionDbContext db = await observation.Services.GetRequiredService<IDbContextFactory<LogAdmissionDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
                await MigrateSchedulingAsync(observationDb.ConnectionString, token);
                string address = observation.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single(x => x.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
                resources.Services.GetRequiredService<IConfiguration>()["Services:Observability:Url"] = $"https://localhost:{new Uri(address).Port}";
                // The source verifier uses the real observation host; test-local TLS is pinned to this certificate.
                // Register approved identities directly so Collector delivery tests do not depend on approval UI.
                SourceCredentialIssue sourceA, sourceB, monitor;
                await using (AsyncServiceScope scope = observation.Services.CreateAsyncScope())
                {
                    SourceAdministration sources = scope.ServiceProvider.GetRequiredService<SourceAdministration>();
                    sourceA = await sources.IssueAsync("source A", Guid.CreateVersion7(), token);
                    sourceB = await sources.IssueAsync("source B", Guid.CreateVersion7(), token);
                    monitor = await sources.IssueAsync("collector monitor", Guid.CreateVersion7(), token);
                }
                foreach ((SourceCredentialIssue source, string service, string environment) in new[] { (sourceA, "orders", "prod"), (sourceB, "billing", "prod"), (monitor, "vigiloom-collector", "monitoring") })
                {
                    ApplicationService approved = new(source.SourceId, service, environment, service, "", DateTimeOffset.UtcNow);
                    await using (ResourcesDbContext db = await resourceContexts.CreateDbContextAsync(token)) { db.ApplicationServices.Add(approved); await db.SaveChangesAsync(token); }
                    await using (ServiceObservabilityDbContext db = await observations.CreateDbContextAsync(token))
                    { db.Services.Add(MonitoredService.FromResource(approved.Id, source.SourceId, service, environment, service, approved.ApprovedAt)); await db.SaveChangesAsync(token); }
                }
                string ingressA = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                string ingressB = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                string config = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../deploy/collector/isolated-sources.example.yaml"));
                Assert.IsTrue(File.Exists(config));
                int port = new Uri(address).Port;
                string[] hostMapping = OperatingSystem.IsLinux() ? ["--add-host", "host.docker.internal:host-gateway"] : [];
                await DockerAsync(token, ["run", "-d", "--rm", "--name", name,
                    .. hostMapping,
                    "--mount", $"type=bind,src={directory},dst=/etc/vigiloom/tls,readonly",
                    "--mount", $"type=bind,src={config},dst=/etc/collector.yaml,readonly",
                    "-p", "127.0.0.1::4318", "-p", "127.0.0.1::4328", "-p", "127.0.0.1::4327",
                    "-e", $"VIGILOOM_INGRESS_A_TOKEN={ingressA}", "-e", $"VIGILOOM_INGRESS_B_TOKEN={ingressB}",
                    "-e", $"VIGILOOM_SOURCE_A_TOKEN={sourceA.Secret}", "-e", $"VIGILOOM_SOURCE_B_TOKEN={sourceB.Secret}",
                    "-e", $"VIGILOOM_COLLECTOR_MONITOR_TOKEN={monitor.Secret}",
                    "-e", $"VIGILOOM_COLLECTOR_METRICS_ENDPOINT=https://host.docker.internal:{port}/api/v1/otlp/v1/metrics",
                    "-e", $"VIGILOOM_OTLP_ENDPOINT=https://host.docker.internal:{port}/api/v1/otlp",
                    "otel/opentelemetry-collector-contrib:0.164.0", "--config=/etc/collector.yaml"]);
                int aPort = Port(await DockerAsync(token, "port", name, "4318/tcp"));
                int bPort = Port(await DockerAsync(token, "port", name, "4328/tcp"));
                int grpcPort = Port(await DockerAsync(token, "port", name, "4327/tcp"));
                HttpClientHandler Handler() => new() { ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                    errors is SslPolicyErrors.None or SslPolicyErrors.RemoteCertificateChainErrors && cert is not null && cert.GetCertHashString() == certificate.GetCertHashString() };
                using HttpClient http = new(Handler());
                for (int i = 0; ; i++)
                {
                    try { using HttpResponseMessage ready = await http.GetAsync($"https://localhost:{aPort}/", token); break; }
                    catch (HttpRequestException) when (i < 40) { await Task.Delay(250, token); }
                }
                ExportLogsServiceRequest Payload(string message)
                {
                    Resource resource = new()
                    { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "billing" } },
                        new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } } } };
                    return new ExportLogsServiceRequest { ResourceLogs = { new ResourceLogs { Resource = resource,
                        ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { Body = new AnyValue { StringValue = message } } } } } } } };
                }
                async Task<HttpResponseMessage> SendAsync(int ingressPort, string bearer, string message)
                {
                    using HttpRequestMessage request = new(HttpMethod.Post, $"https://localhost:{ingressPort}/v1/logs");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    request.Content = new ByteArrayContent(Payload(message).ToByteArray());
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                    return await http.SendAsync(request, token);
                }
                using (HttpResponseMessage denied = await SendAsync(bPort, ingressA, "denied")) Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (HttpResponseMessage spoof = await SendAsync(aPort, ingressA, "other-source")) Assert.AreEqual(HttpStatusCode.OK, spoof.StatusCode);
                using (HttpResponseMessage accepted = await SendAsync(bPort, ingressB, "collector-http")) Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                using HttpClientHandler grpcHandler = Handler();
                using GrpcChannel channel = GrpcChannel.ForAddress($"https://localhost:{grpcPort}", new GrpcChannelOptions { HttpHandler = grpcHandler });
                LogsService.LogsServiceClient grpc = new(channel);
                await grpc.ExportAsync(Payload("collector-grpc"), new Metadata { { "authorization", $"Bearer {ingressB}" } }, cancellationToken: token);
                bool sourceARejected = false;
                for (int i = 0; i < 120; i++)
                {
                    await using CentralLogsDbContext db = await logs.CreateDbContextAsync(token);
                    if (await db.LogRecords.CountAsync(token) >= 2)
                    {
                        // The Collector acknowledges ingress before forwarding it. Wait for the rejected export too.
                        string deliveryLog = await DockerAsync(token, true, "logs", name);
                        sourceARejected = deliveryLog.Split('\n').Any(line =>
                            line.Contains("Partial success response", StringComparison.Ordinal) &&
                            line.Contains("\"otelcol.component.id\": \"otlp_http/source-a\"", StringComparison.Ordinal) &&
                            line.Contains("\"dropped_log_records\": 1}", StringComparison.Ordinal));
                        if (!sourceARejected) { await Task.Delay(250, token); continue; }
                        await using ResourcesDbContext candidates = await resourceContexts.CreateDbContextAsync(token);
                        Assert.IsFalse(await candidates.ApplicationCandidates.AnyAsync(x => x.SourceId == sourceA.SourceId && x.ServiceKey == "billing", token));
                        await using ServiceObservabilityDbContext observationDbContext = await observations.CreateDbContextAsync(token);
                        Guid billingId = await observationDbContext.Services.Where(x => x.SourceId == sourceB.SourceId && x.ServiceKey == "billing")
                            .Select(x => x.Id).SingleAsync(token);
                        var saved = await db.LogRecords.Select(x => new { x.ServiceId, x.RecordPayload }).ToArrayAsync(token);
                        Assert.HasCount(2, saved);
                        Assert.IsTrue(saved.All(x => x.ServiceId == billingId));
                        Assert.AreSequenceEqual(new[] { "collector-http", "collector-grpc" },
                            saved.Select(x => LogRecord.Parser.ParseFrom(x.RecordPayload).Body.StringValue).ToArray(), SequenceOrder.InAnyOrder);
                        return;
                    }
                    await Task.Delay(250, token);
                }
                await using CentralLogsDbContext failureDb = await logs.CreateDbContextAsync(token);
                int failureCount = await failureDb.LogRecords.CountAsync(token);
                string collectorLogs = await DockerAsync(token, true, "logs", name);
                Assert.Fail($"Collector delivery did not converge; stored records: {failureCount}; source A export rejected: {sourceARejected}; collector logs: {collectorLogs}");
            }
            finally
            {
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(20));
                try
                {
                    await DockerAsync(cleanup.Token, true, "rm", "-f", name);
                    string? remaining = await DockerAsync(cleanup.Token, "ps", "-aq", "--filter", $"name=^/{name}$");
                    if (!string.IsNullOrWhiteSpace(remaining))
                        throw new InvalidOperationException("Collector container cleanup failed: " + name);
                }
                finally
                {
                    foreach (string? file in new[] { "collector.crt", "collector.key", "platform-ca.crt" }) File.Delete(Path.Combine(directory, file));
                    Directory.Delete(directory);
                }
            }
        }, middle), outer), context.CancellationToken);
    }

    private static async Task MigrateSchedulingAsync(string connection, CancellationToken token)
    {
        DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using SchedulingDbContext db = new(options); await db.Database.MigrateAsync(token);
    }
    private static void RemoveWorkers(IServiceCollection services)
    {
        foreach (ServiceDescriptor? service in services.Where(x => x.ServiceType == typeof(IHostedService) &&
            (x.ImplementationType?.Name is "WorkDispatcher" or "LineAggregationWorker" or "HealthWorker" or "HealthPolicyWorker" or "HealthExpiryWorker" ||
             x.ImplementationFactory?.Method.Name.Contains("AddHostedTemporalWorker", StringComparison.Ordinal) == true)).ToArray()) services.Remove(service);
    }
    private static int Port(string output) => int.Parse(output.Trim().Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
    private static Task<string> DockerAsync(CancellationToken token, params string[] args) => DockerAsync(token, false, args);
    private static async Task<string> DockerAsync(CancellationToken token, bool allowFailure, params string[] args)
    {
        ProcessStartInfo start = new("docker") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string? arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Docker could not start.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(token); Task<string> stderr = process.StandardError.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        string output = await stdout; string error = await stderr;
        if (process.ExitCode != 0 && !allowFailure) throw new InvalidOperationException($"Docker exited with {process.ExitCode}: {error}");
        return output + error;
    }
}
