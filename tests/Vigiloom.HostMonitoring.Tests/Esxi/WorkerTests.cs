using System.Net;
using System.Net.Http.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.Contracts.Devices;
using Vigiloom.HostMonitoring.Esxi;
using Vigiloom.HostMonitoring.Persistence;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class WorkerTests(TestContext context)
{
    [TestMethod, TestCategory("Integration"), TestCategory("Database")]
    public Task PollsAcrossInstancesAndDiscardsResultsAfterDisable() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<HostMonitoringDbContext> options = new DbContextOptionsBuilder<HostMonitoringDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options;
            PooledDbContextFactory<HostMonitoringDbContext> factory = new(options);
            await using HostMonitoringDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            EsxiStore store = new(factory, TimeProvider.System);
            EphemeralDataProtectionProvider keys = new();
            using MemoryCache cache = new(new MemoryCacheOptions());
            Guid device = Guid.CreateVersion7();
            const string host = "node.example.com";
            EsxiLogin login = new() { Username = "operator", Password = "test" };
            using Server server = new(new(device, host, new byte[8], EsxiCredentials.Seal(keys, device, host, login)));
            Collector collector = new(server, keys, new(cache), TimeProvider.System);
            PollWorker Create() => new(server, store, collector, new ChangeSignals(), NullLogger<PollWorker>.Instance);
            using PollWorker first = Create();
            using PollWorker second = Create();
            await Task.WhenAll(first.PollAsync(token), second.PollAsync(token));
            Assert.AreEqual(1, server.Logins);
            EsxiOverview view = (await store.ReadAsync(device, true, true, token))!;
            Assert.AreEqual(EsxiStatus.Partial, view.Status);
            Assert.AreEqual(EsxiStatus.AccessDenied, view.Diagnostics!.Status);
            Assert.AreEqual("node", view.Inventory!.Name);
            Assert.IsEmpty(view.Machines!);
            EsxiSample[] readings = await store.PerformanceAsync(device, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddSeconds(1), token);
            EsxiTraffic received = readings.Single().Traffic.Single();
            Assert.AreEqual(2048d, received.ReceivedBytesPerSecond);
            Assert.IsNull(received.SentBytesPerSecond);

            async Task ExpireAsync() => await db.EsxiStates.ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.DueAt, DateTimeOffset.UtcNow.AddSeconds(-1)), token);
            await ExpireAsync();
            server.DenyLogs = false;
            await first.PollAsync(token);
            EsxiOverview recovered = (await store.ReadAsync(device, true, true, token))!;
            Assert.AreEqual(EsxiStatus.Connected, recovered.Status);
            Assert.AreSequenceEqual(new[] { "newer", "older" }, recovered.Diagnostics!.Logs.Single().Lines);
            await ExpireAsync();
            server.DisableAtLogout = true;
            await second.PollAsync(token);
            Assert.AreEqual(3, server.Logins);
            Assert.AreEqual(2, await db.EsxiReadings.CountAsync(token));
            Assert.AreEqual(recovered.CheckedAt, (await store.ReadAsync(device, false, false, token))!.CheckedAt);
        }, context.CancellationToken);

    private sealed class Server(EsxiTarget target) : HttpMessageHandler, IHttpClientFactory
    {
        public int Logins;
        public bool DenyLogs { get; set; } = true;
        public bool DisableAtLogout { get; set; }
        private bool enabled = true;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("http://resources/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "resources")
            {
                if (request.Method == HttpMethod.Get)
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { target }) };
                return new(enabled ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
            }
            XElement call = XElement.Parse(await request.Content!.ReadAsStringAsync(token)).Elements().Single().Elements().Single();
            string method = call.Name.LocalName;
            XNamespace vim = HostSession.Vim;
            if (method == "Login") Interlocked.Increment(ref Logins);
            if (method == "Logout" && DisableAtLogout) enabled = false;
            string body = method switch
            {
                "RetrieveServiceContent" => "<returnval><about><apiType>HostAgent</apiType></about><sessionManager type='SessionManager'>session</sessionManager><viewManager type='ViewManager'>v</viewManager><rootFolder type='Folder'>root</rootFolder><propertyCollector type='PropertyCollector'>p</propertyCollector><perfManager type='PerformanceManager'>perf</perfManager><diagnosticManager type='DiagnosticManager'>d</diagnosticManager></returnval>",
                "CreateContainerView" => "<returnval>view-1</returnval>",
                "RetrievePropertiesEx" when call.Descendants(vim + "pathSet").Any(path => path.Value == "perfCounter") =>
                    $"<returnval><objects><obj type='PerformanceManager'>perf</obj><propSet><name>perfCounter</name><val>{Counter(7, "received")}{Counter(8, "transmitted")}</val></propSet></objects></returnval>",
                "RetrievePropertiesEx" => "<returnval><objects><obj type='HostSystem'>host</obj><propSet><name>name</name><val>node</val></propSet><propSet><name>vm</name><val/></propSet></objects></returnval>",
                "QueryPerfProviderSummary" => "<returnval><refreshRate>20</refreshRate></returnval>",
                "QueryPerf" => "<returnval><entity>host</entity><value><id><counterId>7</counterId><instance>vmnic0</instance></id><value>2</value></value><value><id><counterId>8</counterId><instance>vmnic0</instance></id><value>-1</value></value></returnval>",
                "QueryDescriptions" => "<returnval><key>hostd</key></returnval>",
                "BrowseDiagnosticLog" when call.Element(vim + "lines")!.Value == "0" => "<returnval><lineEnd>2</lineEnd></returnval>",
                "BrowseDiagnosticLog" => "<returnval><lineText>older</lineText><lineText>newer</lineText></returnval>",
                "Login" or "Logout" => "",
                _ => throw new InvalidOperationException(method)
            };
            bool denied = method == "BrowseDiagnosticLog" && DenyLogs;
            string payload = denied ? "<s:Fault><detail><NoPermissionFault/></detail></s:Fault>"
                : $"<{method}Response xmlns='urn:vim25'>{body}</{method}Response>";
            HttpResponseMessage response = new(denied ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
            {
                Content = new StringContent($"<s:Envelope xmlns:s='http://schemas.xmlsoap.org/soap/envelope/'><s:Body>{payload}</s:Body></s:Envelope>")
            };
            if (method == "Login") response.Headers.Add("Set-Cookie", "vmware_soap_session=sim; Path=/sdk; Secure");
            return response;
        }

        private static string Counter(int id, string name) =>
            $"<PerfCounterInfo><key>{id}</key><groupInfo><key>net</key></groupInfo><rollupType>average</rollupType><unitInfo><key>kiloBytesPerSecond</key></unitInfo><nameInfo><key>{name}</key></nameInfo></PerfCounterInfo>";
    }
}
