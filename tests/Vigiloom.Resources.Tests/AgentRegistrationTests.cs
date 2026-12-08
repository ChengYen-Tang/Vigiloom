using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Resources.Application;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Resources.Application.AgentIdentity;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class AgentRegistrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task EnrollmentAuthenticatesAndRevocationTakesEffect()
    {
        {
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
            {
                HostApplicationBuilder builder = Host.CreateApplicationBuilder();
                builder.Services.AddModuleSqlServer<ResourcesDbContext>(database.ConnectionString, "resources");
                builder.Services.AddSingleton(TimeProvider.System);
                builder.Services.AddScoped<AgentRegistration>();
                builder.Services.AddScoped<IOutboxHandler, TestTemporalOutboxHandler>();
                builder.Services.AddScoped<OutboxWriter>();
                builder.Services.AddScoped<Vigiloom.Infrastructure.Messaging.EventOutbox>();
                builder.Services.AddScoped<ResourceWork>();
                using IHost host = builder.Build();
                IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                await using (SchedulingDbContext scheduling = new(schedulingOptions)) await scheduling.Database.MigrateAsync(token);
                Device device = new("Server", "server.example", true, DateTimeOffset.UtcNow);
                await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
                {
                    await db.Database.MigrateAsync(token);
                    db.Devices.Add(device);
                    await db.SaveChangesAsync(token);
                }
                await host.StartAsync(token);
                try
                {
                    AgentEnrollmentIssue issue;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                        issue = await scope.ServiceProvider.GetRequiredService<AgentRegistration>().IssueAsync(device.Id, Guid.CreateVersion7(), token);
                    Assert.AreEqual(AgentRegistrationStatus.Success, issue.Status);
                    byte[] machineSecret = RandomNumberGenerator.GetBytes(32);
                    byte[] verifier = SHA256.HashData(machineSecret);
                    AgentEnrollmentResult result;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                        result = await scope.ServiceProvider.GetRequiredService<AgentRegistration>().RedeemAsync(issue.Secret, verifier, token);
                    Assert.AreEqual(AgentRegistrationStatus.Success, result.Status);
                    Assert.IsNotNull(result.AgentId);
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        AgentRegistration agents = scope.ServiceProvider.GetRequiredService<AgentRegistration>();
                        Assert.IsNull(await agents.AuthenticateAsync(null, token));
                        Assert.IsNull(await agents.AuthenticateAsync("vlg_not-an-agent-credential", token));
                        Assert.AreEqual(result.AgentId, (await agents.RedeemAsync(issue.Secret, verifier, token)).AgentId);
                        Assert.AreEqual(AgentRegistrationStatus.Invalid, (await agents.RedeemAsync(issue.Secret, new byte[32], token)).Status);
                        Assert.AreEqual(AgentRegistrationStatus.Invalid, (await agents.RecoverAsync(issue.Secret, null, token)).Status);
                    }
                    string credential = AgentCredentials.Encode("vla", result.AgentId.Value, machineSecret);
                    Assert.IsTrue(AgentCredentials.TryDecode(issue.Secret, "vle", out Guid enrollmentId, out byte[]? enrollmentBytes));
                    CryptographicOperations.ZeroMemory(enrollmentBytes);
                    string proof = AgentCredentials.Encode("vlr", enrollmentId, machineSecret);
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                        Assert.AreEqual(result.AgentId, (await scope.ServiceProvider.GetRequiredService<AgentRegistration>().RecoverAsync(issue.Secret, proof, token)).AgentId);
                    byte[] replacementSecret = RandomNumberGenerator.GetBytes(32);
                    string replacement = AgentCredentials.Encode("vla", result.AgentId.Value, replacementSecret);
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        AgentRegistration agents = scope.ServiceProvider.GetRequiredService<AgentRegistration>();
                        byte[] replacementVerifier = SHA256.HashData(replacementSecret);
                        Assert.AreEqual(AgentRegistrationStatus.Success, await agents.BeginRotationAsync(credential, replacementVerifier, token));
                        Assert.AreEqual(AgentRegistrationStatus.Success, await agents.BeginRotationAsync(credential, replacementVerifier, token));
                        Assert.IsNotNull(await agents.AuthenticateAsync(credential, token));
                        Assert.IsNull(await agents.AuthenticateAsync(replacement, token));
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                        Assert.AreEqual(AgentRegistrationStatus.Success, await scope.ServiceProvider.GetRequiredService<AgentRegistration>().FinishRotationAsync(replacement, token));
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        AgentRegistration agents = scope.ServiceProvider.GetRequiredService<AgentRegistration>();
                        Assert.AreEqual(AgentRegistrationStatus.Success, await agents.FinishRotationAsync(replacement, token));
                        Assert.IsNull(await agents.AuthenticateAsync(credential, token));
                        Assert.AreEqual(device.Id, (await agents.AuthenticateAsync(replacement, token))?.DeviceId);
                        Assert.AreEqual(AgentRegistrationStatus.Success, await agents.RevokeAsync(result.AgentId.Value, Guid.CreateVersion7(), token));
                        Assert.IsNull(await agents.AuthenticateAsync(replacement, token));
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                        Assert.AreEqual(AgentRegistrationStatus.Success, await scope.ServiceProvider.GetRequiredService<AgentRegistration>()
                            .RevokeEnrollmentAsync(enrollmentId, Guid.CreateVersion7(), token));
                }
                finally { await host.StopAsync(CancellationToken.None); }
            }, TestContext.CancellationToken);
        }

    }
}
