using System.Runtime.InteropServices;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Security;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Agent.Core.Metrics;
using Vigiloom.Agent.Hosting.Metrics;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Hosting;

/// <summary>Fetches one requested scan at a time and retries reporting until acknowledged.</summary>
internal sealed class YaraScanWorker(AgentYaraClient client, AgentSettingsRuntime settings, AgentMetricSettingsRuntime metrics,
    SamplingBudgetCoordinator budget, IConfiguration configuration,
    TimeProvider clock, ILogger<YaraScanWorker> logger, AgentWorkNotifications? notifications = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        (AgentSettingsOwner Owner, QueuedBatch Batch)? pending = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            string? directory = configuration["Vigiloom:Agent:StateDirectory"];
            string? server = configuration["Vigiloom:Agent:Server"];
            if (!string.IsNullOrWhiteSpace(directory) && Uri.TryCreate(server, UriKind.Absolute, out Uri? uri))
            {
                try
                {
                    IdentityVault vault = new(directory);
                    await using IAsyncDisposable ownership = vault.AcquireYaraOwnership();
                    AgentSettingsOwner? owner = await AgentSettingsClient.GetOwnerAsync(vault, uri, stoppingToken);
                    if (!IsCurrent(directory, server) || owner is null || pending is { } old && old.Owner != owner) pending = null;
                    if (settings.Current.IsEnabled(AgentFeatures.Yara) && owner is not null && pending is null && await client.NextAsync(vault, uri, stoppingToken) is { } job &&
                        IsCurrent(directory, server) && job.AgentId == owner.AgentId && await AgentSettingsClient.GetOwnerAsync(vault, uri, stoppingToken) == owner)
                    {
                        DurableBatchQueue? queue = new(vault, owner.AgentId);
                        if (!await queue.ContainsForOwnerAsync(job.Id, owner, stoppingToken) && IsCurrent(directory, server) &&
                            await AgentSettingsClient.GetOwnerAsync(vault, uri, stoppingToken) == owner)
                        {
                            YaraScanReport? result = await ScanWithCancellationAsync(vault, uri, directory, job, owner, stoppingToken);
                            if (result is not null)
                            {
                                DateTimeOffset now = clock.GetUtcNow();
                                YaraResultBatch batch = new(YaraResultBatchCodec.SchemaVersion, job.Id, now, result);
                                pending = (owner, new(job.Id, now, 1, YaraResultBatchCodec.Serialize(batch)));
                            }
                        }
                    }
                    if (pending is { } current && owner == current.Owner && IsCurrent(directory, server))
                    {
                        DurableBatchQueue queue = new(vault, owner.AgentId);
                        EnqueueResult result = await queue.EnqueueManyForOwnerAsync([current.Batch], owner, stoppingToken);
                        if (result is EnqueueResult.Queued or EnqueueResult.AlreadyQueued or EnqueueResult.OwnerChanged) pending = null;
                        else logger.LogWarning("YARA result could not be queued: {Status}.", result);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
                {
                    logger.LogWarning("YARA scan or result delivery failed: {ErrorType}.", error.GetType().Name);
                }
            }
            double seconds = settings.Current.SettingsPollSeconds * (0.8 + Random.Shared.NextDouble() * 0.4);
            try
            {
                if (notifications is null) await Task.Delay(TimeSpan.FromSeconds(seconds), clock, stoppingToken);
                else await notifications.WaitForScanAsync(TimeSpan.FromSeconds(seconds), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    internal static string? ResolveExecutable(IConfiguration configuration)
    {
        string name = OperatingSystem.IsWindows() ? RuntimeInformation.ProcessArchitecture == Architecture.X86 ? "yara32.exe" : "yara64.exe" : "yara";
        string? configured = configuration["Vigiloom:Agent:ToolsDirectory"];
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
        {
            string installed = Path.Combine(configured, name);
            if (File.Exists(installed)) return installed;
        }
        // An Agent started by a pre-1.0.3 Updater may not have the service variable yet.
        if (OperatingSystem.IsWindows())
        {
            DirectoryInfo? root = new DirectoryInfo(AppContext.BaseDirectory).Parent;
            if (root?.Name == "staging") root = root.Parent;
            if (root?.Name == "Agent" && root.Parent is { } installation)
            {
                string shared = Path.Combine(installation.FullName, "Tools", name);
                if (File.Exists(shared)) return shared;
            }
        }
        string bundled = Path.Combine(AppContext.BaseDirectory, "tools", name);
        if (OperatingSystem.IsLinux() && File.Exists(bundled)) return bundled;
        string local = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(local)) return local;
        if (OperatingSystem.IsLinux())
            foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                if (Path.IsPathFullyQualified(directory) && File.Exists(Path.Combine(directory, name))) return Path.Combine(directory, name);
        return null;
    }

    private bool IsCurrent(string directory, string server) =>
        string.Equals(directory, configuration["Vigiloom:Agent:StateDirectory"], StringComparison.Ordinal) &&
        string.Equals(server, configuration["Vigiloom:Agent:Server"], StringComparison.Ordinal);

    private async Task<YaraScanReport?> ScanWithCancellationAsync(IdentityVault vault, Uri server, string directory,
        YaraScanJob job, AgentSettingsOwner owner, CancellationToken stoppingToken)
    {
        using CancellationTokenSource scanStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using CancellationTokenSource pollingStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task monitor = MonitorCancellationAsync();
        try { return await ScanAsync(directory, job, owner, scanStop.Token); }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && scanStop.IsCancellationRequested) { return null; }
        finally
        {
            await pollingStop.CancelAsync();
            try { await monitor; } catch (OperationCanceledException) when (pollingStop.IsCancellationRequested) { }
        }

        async Task MonitorCancellationAsync()
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), clock, pollingStop.Token);
                try
                {
                    YaraScanJob? next = await client.NextAsync(vault, server, pollingStop.Token);
                    if (next?.Id != job.Id) { await scanStop.CancelAsync(); return; }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException)
                { logger.LogWarning("Could not check YARA cancellation: {ErrorType}.", ex.GetType().Name); }
                catch (OperationCanceledException) when (!pollingStop.IsCancellationRequested)
                { logger.LogWarning("Checking YARA cancellation timed out."); }
            }
        }
    }

    private async Task<YaraScanReport?> ScanAsync(string directory, YaraScanJob job, AgentSettingsOwner owner, CancellationToken token)
    {
        YaraScanRequest? request = job.Request;
        if (job.Id.Version != 7 || request is null || string.IsNullOrWhiteSpace(request.FilePath) ||
            !Path.IsPathFullyQualified(request.FilePath) || string.IsNullOrWhiteSpace(request.Rules) || request.Rules.Length > 65536 ||
            request.MaximumBytes is <= 0 or > 1073741824 || request.TimeoutSeconds is < 1 or > 3600)
            return new(YaraScanOutcome.Failed, "", "Invalid scan request.", false, clock.GetUtcNow());
        using MetricResourceMonitor resources = new();
        await using (IAsyncDisposable lease = await budget.AcquireAsync(token))
        {
            Contracts.Agent.AgentMetricSettings? policy = metrics.ForOwner(owner);
            if (policy is null) return null;
            budget.Cpu.SetAllowance(TimeSpan.FromMilliseconds(policy.CpuMillisecondsPerMinute));
            budget.Io.SetAllowance((ulong)policy.IoLimitMiBPerMinute * 1024 * 1024);
            if (budget.Cpu.Delay() > TimeSpan.Zero || budget.Io.Delay() > TimeSpan.Zero ||
                SamplingMemoryBudget.IsExceeded(resources.ReadWorkingSetBytes(), (long)policy.WorkingSetLimitMiB * 1024 * 1024)) return null;
        }
        DateTimeOffset startedAt = clock.GetUtcNow();
        YaraStartBatch start = new(YaraStartBatchCodec.SchemaVersion, Guid.CreateVersion7(), startedAt, job.Id);
        DurableBatchQueue queue = new(new IdentityVault(directory), owner.AgentId);
        EnqueueResult queued = await queue.EnqueueManyForOwnerAsync([new(start.BatchId, startedAt, 1, YaraStartBatchCodec.Serialize(start))], owner, token);
        if (queued is not (EnqueueResult.Queued or EnqueueResult.AlreadyQueued))
        {
            logger.LogWarning("YARA start could not be queued: {Status}.", queued);
            return null;
        }
        string work = Path.Combine(directory, "yara-scans");
        Directory.CreateDirectory(work);
        foreach (string? path in Directory.EnumerateFiles(work, "vigiloom-*.yar*"))
        {
            if (!path.EndsWith(".yar", StringComparison.Ordinal) && !path.EndsWith(".yar.list", StringComparison.Ordinal)) continue;
            string name = Path.GetFileNameWithoutExtension(path.EndsWith(".list", StringComparison.Ordinal) ? path[..^5] : path);
            if (Guid.TryParseExact(name.AsSpan("vigiloom-".Length), "D", out Guid oldId) && oldId.Version == 7) File.Delete(path);
        }
        string rules = Path.Combine(work, $"vigiloom-{job.Id:D}.yar");
        try
        {
            await File.WriteAllTextAsync(rules, request.Rules, token);
            if (ResolveExecutable(configuration) is not { } installed)
                return new(YaraScanOutcome.Unavailable, "", "YARA is not installed.", false, clock.GetUtcNow());
            YaraScanResult result = await YaraScanner.ScanAsync(installed, rules, request.FilePath,
                request.MaximumBytes, TimeSpan.FromSeconds(request.TimeoutSeconds), token, request.Directory, request.ChangedKeys);
            await using (IAsyncDisposable lease = await budget.AcquireAsync(token))
            {
                if (result.CpuTime is { } cpu) budget.Cpu.Record(TimeSpan.Zero, cpu);
                else if (result.Started) budget.Cpu.MarkUnknown();
                if (result.Started && request.Directory && request.ChangedKeys is null) budget.Io.MarkUnknown();
                else budget.Io.Record(new ProcessIoSnapshot(0, 0), new ProcessIoSnapshot((ulong)Math.Max(0, result.InputBytes), 0));
            }
            return new(result.Status switch
            {
                YaraScanStatus.Completed => YaraScanOutcome.Completed, YaraScanStatus.FileTooLarge => YaraScanOutcome.FileTooLarge,
                YaraScanStatus.TimedOut => YaraScanOutcome.TimedOut, YaraScanStatus.Unavailable => YaraScanOutcome.Unavailable,
                _ => YaraScanOutcome.Failed
            }, result.Output, result.Error, result.OutputTruncated, clock.GetUtcNow(), result.EngineVersion);
        }
        finally { if (File.Exists(rules)) File.Delete(rules); }
    }
}
