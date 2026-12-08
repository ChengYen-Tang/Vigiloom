using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Resources.Application.AgentIdentity;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AgentEnrollmentRecoveryTests(TestContext context)
{
    [TestMethod]
    public Task ClientRecoversWhenEnrollmentResponseWasLost() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            TestClock? clock = new() { Now = DateTimeOffset.UtcNow };
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Resources"] = database.ConnectionString }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock);
                    ServiceDescriptor? dispatcher = services.SingleOrDefault(x => x.ImplementationType?.Name == "WorkDispatcher");
                    if (dispatcher is not null) services.Remove(dispatcher);
                });
            });
            DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
            IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            Device device = new("Server", "server.example", true, clock.Now);
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            { await db.Database.MigrateAsync(token); db.Devices.Add(device); await db.SaveChangesAsync(token); }
            AgentEnrollmentIssue issued;
            await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                issued = await scope.ServiceProvider.GetRequiredService<AgentRegistration>().IssueAsync(device.Id, Guid.CreateVersion7(), token);
            Assert.AreEqual(AgentRegistrationStatus.Success, issued.Status);
            string root = Path.Combine(AppContext.BaseDirectory, "agent-recovery-" + Guid.CreateVersion7().ToString("N"));
            try
            {
                IdentityVault vault = new(root);
                using HttpClient client = new(new DropEnrollmentResponse(host.Server.CreateHandler()));
                IdentityClient identity = new(client);
                Uri server = new("https://localhost/");
                await Assert.ThrowsAsync<HttpRequestException>(() => identity.EnrollAsync(vault, server, issued.Secret, token));
                await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token)) Assert.AreEqual(1, await db.Agents.CountAsync(token));
                clock.Now = clock.Now.AddMinutes(16);
                Guid agentId = await identity.EnrollAsync(vault, server, null, token);
                await using IdentityVault.Session session = vault.Acquire();
                IdentityState? state = await session.ReadAsync(token);
                Assert.IsNotNull(state); Assert.AreEqual(agentId, state.AgentId); Assert.IsNull(state.EnrollmentSecret);
                await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
                Assert.AreEqual(agentId, (await verify.Agents.SingleAsync(token)).Id);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        }, context.CancellationToken);

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class DropEnrollmentResponse(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool dropped;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            HttpResponseMessage response = await base.SendAsync(request, token);
            if (!dropped && request.RequestUri?.AbsolutePath == "/api/v1/agent/enroll" && response.IsSuccessStatusCode)
            { dropped = true; response.Dispose(); throw new HttpRequestException("Enrollment response lost after commit."); }
            return response;
        }
    }
}
