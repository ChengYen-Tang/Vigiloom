using System.Net;
using System.Net.Http.Json;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class ServerChangeTests(TestContext context)
{
    private static readonly Uri Old = new("https://offline.invalid/");
    private static readonly Uri Next = new("https://new.invalid/gateway");
    private const string Normalized = "https://new.invalid/gateway/";
    private readonly Guid agent = Guid.CreateVersion7();
    private readonly Guid device = Guid.CreateVersion7();
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "relocate-" + Guid.CreateVersion7().ToString("N"));
    private readonly string secret = Convert.ToBase64String(new byte[32]).TrimEnd('=');

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private async Task<IdentityVault> CreateVaultAsync()
    {
        IdentityVault vault = new(root);
        await using IdentityVault.Session session = vault.Acquire();
        await session.WriteAsync(new() { Server = Old.AbsoluteUri, AgentId = agent, MachineSecret = secret }, context.CancellationToken);
        await session.WriteSettingsAsync(new(AgentSettingsSnapshot.Create(AgentSettings.Default), DateTimeOffset.UtcNow,
            Guid.CreateVersion7(), agent, Old.AbsoluteUri), context.CancellationToken);
        return vault;
    }

    [TestMethod]
    public async Task RebindAndOfflineRollbackRetainCredentialsSettingsQueueAndLossCounters()
    {
        CancellationToken token = context.CancellationToken;
        IdentityVault vault = await CreateVaultAsync();
        QueuedBatch batch = new(Guid.CreateVersion7(), DateTimeOffset.UtcNow, 1, "sample"u8.ToArray());
        DurableBatchQueue queue = new(vault, agent, 4096, 4);
        Assert.AreEqual(EnqueueResult.Queued, await queue.EnqueueManyAsync([batch], token));
        MetricLossSnapshot loss;
        await using (MetricLossLedger ledger = await MetricLossLedger.StartAsync(vault, new(agent, Old.AbsoluteUri, root), token))
        {
            await ledger.RecordAsync(1, 1, 5, token);
            loss = await ledger.ReadAsync(token);
        }
        AgentAppliedSettings? original;
        await using (IdentityVault.Session session = vault.Acquire()) original = await session.ReadSettingsAsync(token);
        Assert.IsNotNull(original);
        using Destination handler = new(agent, device);
        using HttpClient client = new(handler);
        await new ServerChange(client).ApplyAsync(vault, Old, Next, device, token);
        await AssertOwnerAsync(Normalized);
        Assert.IsNull(await IdentityClient.ReadMachineCredentialAsync(vault, Old, token));
        await ServerChange.RestoreAsync(vault, Next, Old, token);
        await AssertOwnerAsync(Old.AbsoluteUri);
        Assert.AreEqual(1, handler.Calls);

        async Task AssertOwnerAsync(string server)
        {
            Assert.AreEqual($"vla_{agent:D}.{secret}", await IdentityClient.ReadMachineCredentialAsync(vault, new(server), token));
            Assert.AreEqual(batch.BatchId, (await queue.PeekAsync(token))?.BatchId);
            await using IdentityVault.Session session = vault.Acquire();
            Assert.AreEqual(original with { Server = server }, await session.ReadSettingsAsync(token));
            Assert.AreEqual(loss, MetricLossLedger.ReadLocked(session, new(agent, server, root)));
        }
    }

    [TestMethod]
    [DataRow("agent")]
    [DataRow("device")]
    [DataRow("denied")]
    public async Task RejectWrongDestinationBeforeChangingState(string reason)
    {
        IdentityVault vault = await CreateVaultAsync();
        using Destination handler = new(reason == "agent" ? Guid.CreateVersion7() : agent,
            reason == "device" ? Guid.CreateVersion7() : device, reason == "denied");
        using HttpClient client = new(handler);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            new ServerChange(client).ApplyAsync(vault, Old, Next, device, context.CancellationToken));
        await using IdentityVault.Session session = vault.Acquire();
        Assert.AreEqual(Old.AbsoluteUri, (await session.ReadAsync(context.CancellationToken))?.Server);
        Assert.AreEqual(Old.AbsoluteUri, (await session.ReadSettingsAsync(context.CancellationToken))?.Server);
    }

    [TestMethod]
    public async Task FailedLedgerUpdateKeepsOriginalSettings()
    {
        IdentityVault vault = await CreateVaultAsync();
        await File.WriteAllTextAsync(Path.Combine(root, "metric-loss.db"), "damaged", context.CancellationToken);
        using Destination handler = new(agent, device);
        using HttpClient client = new(handler);
        await Assert.ThrowsExactlyAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            new ServerChange(client).ApplyAsync(vault, Old, Next, device, context.CancellationToken));
        await using IdentityVault.Session session = vault.Acquire();
        Assert.AreEqual(Old.AbsoluteUri, (await session.ReadSettingsAsync(context.CancellationToken))?.Server);
        Assert.AreEqual(Old.AbsoluteUri, (await session.ReadAsync(context.CancellationToken))?.Server);
    }

    [TestMethod]
    public async Task InvalidSavedStateRollsBackLedgerOwnership()
    {
        CancellationToken token = context.CancellationToken;
        IdentityVault vault = await CreateVaultAsync();
        MetricLossSnapshot before;
        await using (MetricLossLedger ledger = await MetricLossLedger.StartAsync(vault, new(agent, Old.AbsoluteUri, root), token))
            before = await ledger.ReadAsync(token);
        await using (IdentityVault.Session session = vault.Acquire())
        {
            AgentAppliedSettings? saved = await session.ReadSettingsAsync(token);
            Assert.IsNotNull(saved);
            await session.WriteSettingsAsync(saved with { AgentId = Guid.CreateVersion7() }, token);
        }
        using Destination handler = new(agent, device);
        using HttpClient client = new(handler);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            new ServerChange(client).ApplyAsync(vault, Old, Next, device, token));
        await using IdentityVault.Session check = vault.Acquire();
        Assert.AreEqual(Old.AbsoluteUri, (await check.ReadAsync(token))?.Server);
        Assert.AreEqual(before, MetricLossLedger.ReadLocked(check, new(agent, Old.AbsoluteUri, root)));
    }

    [TestMethod]
    public async Task MismatchedLocalConfigurationSendsNothing()
    {
        IdentityVault vault = await CreateVaultAsync();
        using Destination handler = new(agent, device);
        using HttpClient client = new(handler);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            new ServerChange(client).ApplyAsync(vault, Next, Next, device, context.CancellationToken));
        Assert.AreEqual(0, handler.Calls);
    }

    private sealed class Destination(Guid agent, Guid device, bool denied = false) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(Normalized + "api/v1/agent/identity", request.RequestUri?.AbsoluteUri);
            Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(new HttpResponseMessage(denied ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AgentIdentityResponse(agent, device))
            });
        }
    }
}
