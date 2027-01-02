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
    [TestMethod]
    [DataRow("CounterInfo", EsxiStatus.AccessDenied, 0)]
    [DataRow("FetchStats", EsxiStatus.Timeout, 1)]
    public async Task UnavailableCpuPreservesOtherResults(string failure, EsxiStatus expected, int releases)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        using Server server = new(new(Guid.CreateVersion7(), "node.example.com", new byte[8], []))
        {
            DenyRuntime = false, DenyCpu = failure == "CounterInfo", SecondFetch = deadline.Cancel
        };
        await using HostSession session = await HostSession.ConnectAsync(server, server.Target.Address, "operator", "test", deadline.Token);
        EsxiRuntime runtime = await RuntimeReader.ReadAsync(session, "host", DateTimeOffset.UtcNow, deadline.Token);
        Assert.AreEqual(expected, runtime.CpuStatus);
        Assert.AreEqual(EsxiStatus.Connected, runtime.ProcessStatus);
        Assert.IsNull(Assert.ContainsSingle(runtime.Processes).CpuPercent);
        Assert.AreEqual(443, Assert.ContainsSingle(runtime.Listeners).Port);
        Assert.AreEqual(releases, server.Releases);
    }

    [TestMethod]
    public async Task PollDeadlineDuringListenersPreservesCompletedProcesses()
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        using Server server = new(new(Guid.CreateVersion7(), "node.example.com", new byte[8], []))
        {
            DenyRuntime = false, ListenerStarted = deadline.Cancel
        };
        await using HostSession session = await HostSession.ConnectAsync(server, server.Target.Address, "operator", "test", deadline.Token);
        EsxiRuntime runtime = await RuntimeReader.ReadAsync(session, "host", DateTimeOffset.UtcNow, deadline.Token);
        Assert.AreEqual(EsxiStatus.Connected, runtime.ProcessStatus);
        Assert.AreEqual("hostd", Assert.ContainsSingle(runtime.Processes).Name);
        Assert.AreEqual(EsxiStatus.Timeout, runtime.ListenerStatus);
        Assert.IsEmpty(runtime.Listeners);
    }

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
            Assert.IsNull(view.Runtime);
            EsxiRuntime denied = (await store.ReadAsync(device, false, false, token, runtime: true))!.Runtime!;
            Assert.AreEqual(EsxiStatus.AccessDenied, denied.ProcessStatus);
            Assert.AreEqual(EsxiStatus.AccessDenied, denied.ListenerStatus);
            Assert.IsEmpty(view.Machines!);
            EsxiSample[] readings = await store.PerformanceAsync(device, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddSeconds(1), token);
            EsxiTraffic received = readings.Single().Traffic.Single();
            Assert.AreEqual(2048d, received.ReceivedBytesPerSecond);
            Assert.IsNull(received.SentBytesPerSecond);

            async Task ExpireAsync() => await db.EsxiStates.ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.DueAt, DateTimeOffset.UtcNow.AddSeconds(-1)), token);
            await ExpireAsync();
            server.DenyLogs = false;
            server.DenyRuntime = false;
            await first.PollAsync(token);
            EsxiOverview recovered = (await store.ReadAsync(device, true, true, token, runtime: true))!;
            Assert.AreEqual(EsxiStatus.Connected, recovered.Status);
            Assert.AreEqual(new EsxiProcess(32, "hostd", 22, 25), Assert.ContainsSingle(recovered.Runtime!.Processes));
            Assert.AreEqual(EsxiStatus.Connected, recovered.Runtime.CpuStatus);
            Assert.AreEqual(1, server.Releases);
            Assert.AreEqual(new EsxiListener("tcp", "::", 443, 32, "hostd-worker"), Assert.ContainsSingle(recovered.Runtime.Listeners));
            Assert.AreEqual(recovered.ObservedAt, recovered.Runtime.ObservedAt);
            Assert.AreEqual(EsxiStatus.Connected, recovered.Runtime.ListenerStatus);
            Assert.AreEqual(EsxiStatus.Connected, recovered.Runtime.ProcessStatus);
            Assert.AreSequenceEqual(new[] { "newer", "older" }, recovered.Diagnostics!.Logs.Single().Lines);
            server.DenyProcesses = true;
            PollResult limited = await collector.CollectAsync(server.Target, token);
            Assert.AreEqual(EsxiStatus.Connected, limited.Status);
            Assert.AreEqual(EsxiStatus.AccessDenied, limited.Snapshot!.Runtime!.ProcessStatus);
            Assert.IsNull(limited.Snapshot.Runtime.CpuStatus);
            Assert.AreEqual(1, server.Releases);
            Assert.AreEqual(EsxiStatus.Connected, limited.Snapshot.Runtime.ListenerStatus);
            Assert.AreEqual("hostd-worker", Assert.ContainsSingle(limited.Snapshot.Runtime.Listeners).WorldName);
            await ExpireAsync();
            server.DisableAtLogout = true;
            await second.PollAsync(token);
            Assert.AreEqual(4, server.Logins);
            Assert.AreEqual(2, await db.EsxiReadings.CountAsync(token));
            Assert.AreEqual(recovered.CheckedAt, (await store.ReadAsync(device, false, false, token))!.CheckedAt);
        }, context.CancellationToken);

    private sealed class Server(EsxiTarget target) : HttpMessageHandler, IHttpClientFactory
    {
        public int Logins;
        public EsxiTarget Target => target;
        public Action? ListenerStarted { get; init; }
        public bool DenyCpu { get; init; }
        public Action? SecondFetch { get; init; }
        public int Releases { get; private set; }
        private int fetches;
        public bool DenyProcesses { get; set; }
        public bool DenyLogs { get; set; } = true;
        public bool DenyRuntime { get; set; } = true;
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
            if (call.Element(vim + "method")?.Value == "vim.EsxCLI.network.ip.connection.list")
            {
                ListenerStarted?.Invoke();
                token.ThrowIfCancellationRequested();
            }
            if (method == "Login") Interlocked.Increment(ref Logins);
            if (method == "Logout" && DisableAtLogout) enabled = false;
            string body = method switch
            {
                "RetrieveServiceContent" => "<returnval><about><apiType>HostAgent</apiType></about><sessionManager type='SessionManager'>session</sessionManager><viewManager type='ViewManager'>v</viewManager><rootFolder type='Folder'>root</rootFolder><propertyCollector type='PropertyCollector'>p</propertyCollector><perfManager type='PerformanceManager'>perf</perfManager><diagnosticManager type='DiagnosticManager'>d</diagnosticManager><serviceManager type='ServiceManager'>mgr</serviceManager></returnval>",
                "RetrievePropertiesEx" when call.Descendants(vim + "pathSet").Any(path => path.Value == "service") =>
                    "<returnval><objects><obj type='ServiceManager'>mgr</obj><propSet><name>service</name><val><ServiceManagerServiceInfo><serviceName>Esxtop</serviceName><service type='SimpleCommand'>stats</service></ServiceManagerServiceInfo></val></propSet></objects></returnval>",
                "ExecuteSimpleCommand" => CpuReply(call, token),
                "CreateContainerView" => "<returnval>view-1</returnval>",
                "RetrievePropertiesEx" when call.Descendants(vim + "pathSet").Any(path => path.Value == "perfCounter") =>
                    $"<returnval><objects><obj type='PerformanceManager'>perf</obj><propSet><name>perfCounter</name><val>{Counter(7, "received")}{Counter(8, "transmitted")}</val></propSet></objects></returnval>",
                "RetrievePropertiesEx" => "<returnval><objects><obj type='HostSystem'>host</obj><propSet><name>name</name><val>node</val></propSet><propSet><name>vm</name><val/></propSet></objects></returnval>",
                "QueryPerfProviderSummary" => "<returnval><refreshRate>20</refreshRate></returnval>",
                "QueryPerf" => "<returnval><entity>host</entity><value><id><counterId>7</counterId><instance>vmnic0</instance></id><value>2</value></value><value><id><counterId>8</counterId><instance>vmnic0</instance></id><value>-1</value></value></returnval>",
                "QueryDescriptions" => "<returnval><key>hostd</key></returnval>",
                "RetrieveManagedMethodExecuter" when call.Element(vim + "_this")!.Value == "host" =>
                    "<returnval type='ReflectManagedMethodExecuter'>exec</returnval>",
                "ExecuteSoap" => RuntimeReply(call),
                "BrowseDiagnosticLog" when call.Element(vim + "lines")!.Value == "0" => "<returnval><lineEnd>2</lineEnd></returnval>",
                "BrowseDiagnosticLog" => "<returnval><lineText>older</lineText><lineText>newer</lineText></returnval>",
                "Login" or "Logout" => "",
                _ => throw new InvalidOperationException(method)
            };
            bool denied = method == "BrowseDiagnosticLog" && DenyLogs || method == "RetrieveManagedMethodExecuter" && DenyRuntime ||
                DenyProcesses && call.Element(vim + "method")?.Value == "vim.EsxCLI.system.process.list" ||
                DenyCpu && call.Element(vim + "arguments")?.Value == "CounterInfo";
            string payload = denied ? "<s:Fault><detail><NoPermissionFault/></detail></s:Fault>"
                : $"<{method}Response xmlns='urn:vim25'>{body}</{method}Response>";
            HttpResponseMessage response = new(denied ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
            {
                Content = new StringContent($"<s:Envelope xmlns:s='http://schemas.xmlsoap.org/soap/envelope/'><s:Body>{payload}</s:Body></s:Envelope>")
            };
            if (method == "Login") response.Headers.Add("Set-Cookie", "vmware_soap_session=sim; Path=/sdk; Secure");
            return response;
        }

        private string CpuReply(XElement call, CancellationToken token)
        {
            Assert.AreEqual("stats", call.Element(HostSession.Vim + "_this")!.Value);
            switch (call.Elements(HostSession.Vim + "arguments").Single().Value)
            {
                case "CounterInfo":
                    return "<returnval>|Server|MinFetchIntervalInUsec,U64|TimeStampInUsec,U64|\n|VCPU|VCPUID,U32|IsValid,B|WorldName,STR|UpTimeInUsec,U64|UsedTimeInUsec,U64|</returnval>";
                case "FetchStats":
                    if (++fetches == 2) SecondFetch?.Invoke();
                    token.ThrowIfCancellationRequested();
                    return $"<returnval>==COUNTER-VALUE==\n|Server|1000|{fetches * 1000000}|\n|VCPU|32|1|hostd|{90000000 + fetches * 1000000}|{fetches * 250000}|</returnval>";
                case "FreeStats":
                    token.ThrowIfCancellationRequested();
                    Releases++;
                    return "";
                default:
                    throw new InvalidOperationException();
            }
        }

        private static string RuntimeReply(XElement call)
        {
            XNamespace vim = HostSession.Vim;
            Assert.AreEqual("exec", call.Element(vim + "_this")!.Value);
            Assert.AreEqual("urn:vim25/5.0", call.Element(vim + "version")!.Value);
            Assert.IsEmpty(call.Elements(vim + "argument"));
            string row = (call.Element(vim + "method")!.Value, call.Element(vim + "moid")!.Value) switch
            {
                ("vim.EsxCLI.system.process.list", "ha-cli-handler-system-process") =>
                    "<id>32</id><cartelId>22</cartelId><name>hostd</name><commandLine>excluded</commandLine>",
                ("vim.EsxCLI.network.ip.connection.list", "ha-cli-handler-network-ip-connection") =>
                    "<proto>tcp</proto><localAddress>[::]:443</localAddress><state>LISTEN</state><worldId>32</worldId><worldName>hostd-worker</worldName>",
                _ => throw new InvalidOperationException()
            };
            return new XElement(vim + "returnval", new XElement(vim + "response",
                $"<obj xmlns='urn:vim25' xmlns:xsi='{HostSession.Xsi}' xsi:type='ArrayOfDataObject'><DataObject>{row}</DataObject></obj>")).ToString();
        }

        private static string Counter(int id, string name) =>
            $"<PerfCounterInfo><key>{id}</key><groupInfo><key>net</key></groupInfo><rollupType>average</rollupType><unitInfo><key>kiloBytesPerSecond</key></unitInfo><nameInfo><key>{name}</key></nameInfo></PerfCounterInfo>";
    }
}
