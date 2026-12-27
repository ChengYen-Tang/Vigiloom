using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Agent.Platforms.Linux.Virtualization;
using Vigiloom.Agent.Core.Updates;
using Microsoft.Win32;
using System.Runtime.Versioning;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Hosting;

internal sealed class VirtualMachineWorker(AgentBatchClient client, AgentSettingsRuntime settings,
    IConfiguration configuration, TimeProvider clock, ILogger<VirtualMachineWorker> logger) : BackgroundService
{
    private readonly KvmReader linux = new();
    private AgentSettingsOwner? cleared;

    [SupportedOSPlatform("windows")]
    private static bool HyperVInstalled
    {
        get
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\vmms");
            return key is not null;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(VmBatch.IntervalSeconds), clock);
        do
        {
            try { await ReportAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning("VM report unavailable ({Reason})", ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task ReportAsync(CancellationToken token)
    {
        string? directory = configuration["Vigiloom:Agent:StateDirectory"];
        if (string.IsNullOrWhiteSpace(directory) || !Uri.TryCreate(configuration["Vigiloom:Agent:Server"], UriKind.Absolute, out Uri? server)) return;
        IdentityVault vault = new(directory);
        Hypervisor provider = !settings.Current.IsEnabled(AgentFeatures.Metrics) ? Hypervisor.None :
            OperatingSystem.IsWindows() && HyperVInstalled ? Hypervisor.HyperV :
            OperatingSystem.IsLinux() && KvmReader.Installed ? Hypervisor.Kvm : Hypervisor.None;
        if (provider == Hypervisor.None && cleared is not null && settings.Applied?.AgentId == cleared.AgentId &&
            cleared.Matches(cleared.AgentId, IdentityClient.NormalizeServer(server), vault)) return;
        AgentSettingsOwner? owner = await AgentSettingsClient.GetOwnerAsync(vault, server, token);
        if (owner is null || provider == Hypervisor.None && cleared == owner) return;
        cleared = null;
        DateTimeOffset now = clock.GetUtcNow();
        VmBatch batch = new(VmBatch.Version, Guid.CreateVersion7(), now, provider, VmCollection.Complete, []);
        if (provider != Hypervisor.None)
        {
            try
            {
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(40));
                IReadOnlyList<VirtualMachine> items = OperatingSystem.IsWindows()
                    ? await WindowsUpdaterClient.ReadMachinesAsync(deadline.Token) : await linux.ReadAsync(now, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                batch = batch with { Items = items };
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                batch = batch with { Status = ex is UnauthorizedAccessException ? VmCollection.PermissionDenied : VmCollection.Failed };
            }
            if (!settings.Current.IsEnabled(AgentFeatures.Metrics)) return;
        }
        BatchSendResult result;
        try { result = await client.SendMachinesAsync(vault, owner, batch, token); }
        catch (ArgumentException) when (batch.Items.Count > 0)
        {
            // Never claim that an oversized or invalid inventory was a complete empty host.
            result = await client.SendMachinesAsync(vault, owner, batch with { Status = VmCollection.Failed, Items = [] }, token);
        }
        if (provider == Hypervisor.None && result is BatchSendResult.Delivered or BatchSendResult.Deferred) cleared = owner;
    }
}
