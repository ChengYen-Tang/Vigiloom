using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Security;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Security.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostLogWorkReceiptTests(TestContext context)
{
    [TestMethod]
    public Task RetriedAcknowledgementDoesNotRepeatSecurityAnalysis() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            IConfigurationRoot settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Security"] = database.ConnectionString }).Build();
            TestHandler sigma = new(HostLogDispatch.MessageType);
            TestHandler ioc = new(HostLogDispatch.IocMessageType);
            TestClients operations = new();
            SecurityWorkHandler handler = new(settings, operations, [sigma, ioc]);
            Guid delivery = Guid.CreateVersion7();
            ServiceWork work = new(HostLogDispatch.CombinedMessageType, "{}", delivery.ToString("D"));
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => handler.ExecuteAsync(work, token));
            await handler.ExecuteAsync(work, token);
            Assert.AreEqual(1, sigma.Calls);
            Assert.AreEqual(1, ioc.Calls);
            Assert.AreEqual(2, operations.Calls);
        }, context.CancellationToken);

    private sealed class TestHandler(string type) : IOutboxHandler
    {
        public string MessageType => type;
        public int Calls { get; private set; }
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token)
        { Calls++; return Task.CompletedTask; }
    }
    private sealed class TestClients : IHttpClientFactory
    {
        private readonly Handler handler = new();
        public int Calls => handler.Calls;
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("http://operations/") };
        private sealed class Handler : HttpMessageHandler
        {
            public int Calls { get; private set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Contains("/internal/v1/host-logs/security-work/", request.RequestUri!.AbsolutePath);
                Calls++;
                return Task.FromResult(new HttpResponseMessage(Calls == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent));
            }
        }
    }
}
