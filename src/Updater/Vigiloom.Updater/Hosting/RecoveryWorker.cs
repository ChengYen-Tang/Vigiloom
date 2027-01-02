using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Vigiloom.BuildingBlocks.Networking;
using Vigiloom.Contracts.Agent;
using Vigiloom.UpdateSecurity;
using Vigiloom.Updater.Core.Packages;
using Vigiloom.Updater.Core.Transport;
using Vigiloom.Updater.Core.Updates;
using Vigiloom.Updater.Core.Watchdog;
using Vigiloom.Contracts.Agent.Diagnostics;
using NuGet.Versioning;

namespace Vigiloom.Updater.Hosting;

/// <summary>Owns recovery and serial update processing for one installed Agent.</summary>
internal sealed class RecoveryWorker(IConfiguration configuration, IHostApplicationLifetime lifetime, ILogger<RecoveryWorker> logger) : BackgroundService
{
    private (Guid Id, UpdatePhase Phase)? lastLoggedUpdate;

    // Requests and recovery run serially and can observe the same journal entry on every poll.
    internal void LogUpdatePhase(Guid id, UpdatePhase phase)
    {
        if (lastLoggedUpdate == (id, phase)) return;
        lastLoggedUpdate = (id, phase);
        LogLevel level = phase is UpdatePhase.Failed or UpdatePhase.RollbackFailed ? LogLevel.Warning : LogLevel.Information;
        logger.Log(level, "Updater update {UpdateId}: {Phase}.", id, phase);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? root = configuration["Vigiloom:Updater:InstallationRoot"];
        string? stateDirectory = configuration["Vigiloom:Updater:StateDirectory"];
        if (!IsAbsoluteDirectory(root) || !IsAbsoluteDirectory(stateDirectory))
        {
            logger.LogError("Updater installation and state directories must both be absolute, non-root paths.");
            lifetime.StopApplication();
            return;
        }
        IAgentServiceProbe runtime;
        if (OperatingSystem.IsWindows()) runtime = new WindowsAgentRuntime(root!);
        else if (OperatingSystem.IsLinux()) runtime = new SystemdAgentRuntime(root!);
        else { logger.LogError("Updater is not supported on this operating system."); lifetime.StopApplication(); return; }

        FileStream ownership;
        try
        {
            // The installer protects this directory. Hold the lock through recovery and all updates;
            // it is tied to the installation, even if a second process has a different state path.
            ownership = new FileStream(Path.Combine(root!, "updater.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Updater cannot acquire installation ownership: {ErrorType}.", error.GetType().Name);
            lifetime.StopApplication();
            return;
        }
        await using (ownership)
        {
            UpdateJournal journal = new(stateDirectory!);
            UpdateCoordinator? coordinator = new(journal, runtime);
            if (!await RecoverAsync(coordinator, runtime, root!, stoppingToken))
            {
                if (!stoppingToken.IsCancellationRequested) lifetime.StopApplication();
                return;
            }
            if (!TryGetConfiguration(stateDirectory!, out Settings? options))
            {
                logger.LogInformation("Updater handoff is inactive until installation settings are configured.");
                lifetime.StopApplication();
                return;
            }

            try
            {
                try { await LocalPackageCache.CleanupInterruptedDownloadsAsync(options!.CacheDirectory, stoppingToken); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { logger.LogWarning("Updater could not clean interrupted downloads: {ErrorType}.", error.GetType().Name); }
                using HttpClient http = new(ServerConnection.CreateHandler(TimeSpan.FromMinutes(5)))
                    { Timeout = Timeout.InfiniteTimeSpan };
                TimeProvider clock = TimeProvider.System;
                UpdateResultDelivery delivery = new(http, journal, clock);
                MachineCredentialStore credentialStore = new(stateDirectory!);
                CentralAssignmentClient central = new(http, clock);
                using SemaphoreSlim serial = new(1, 1);
                async Task<bool> StageCredentialAsync(UpdateHandoff request, CancellationToken token)
                {
                    await serial.WaitAsync(token);
                    try
                    {
                        CurrentAssignment? status = await central.GetCurrentAsync(options!.Server, options.DeviceId, request.Credential, token);
                        if (status.Status == CurrentAssignmentStatus.Unauthorized)
                            status = await central.GetCurrentAsync(options.Server, options.DeviceId, request.PendingCredential!, token);
                        if (status.Status is not (CurrentAssignmentStatus.Available or CurrentAssignmentStatus.Changed)) return false;
                        await credentialStore.StageAsync(request.Credential, request.PendingCredential!, token);
                        return true;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        logger.LogWarning("Updater could not stage credential rotation: {ErrorType}.", error.GetType().Name);
                        return false;
                    }
                    finally { serial.Release(); }
                }
                await using ILocalUpdateListener listener = CreateListener(options!, StageCredentialAsync);
                UpdateRequestProcessor processor = new(central,
                    new CentralPackageAcquirer(options!.Server, options.CacheDirectory, clock),
                    new UpdateTransaction(http, journal, runtime, clock), journal, runtime, options.Server,
                    options.DeviceId, root!, options.RuntimeIdentifier, options.UpdaterVersion,
                    delivery, credentialStore.WriteAsync);
                await StartPendingReplacementAsync(journal, runtime, root!, stateDirectory!, options.UpdaterVersion, stoppingToken);
                async Task HandleAsync(UpdateHandoff request, CancellationToken token)
                {
                    await serial.WaitAsync(token);
                    try
                    {
                        try
                        {
                            UpdateRequestResult result = await processor.ProcessAsync(request, token);
                            if (result.State is { } state) LogUpdatePhase(state.Id, state.Phase);
                            else if (result.Assignment != CurrentAssignmentStatus.Changed)
                                logger.LogWarning("Updater request result: {Assignment}.", result.Assignment);
                        }
                        finally
                        {
                            await RecoverAndDeliverAsync(request, recoveryToken => RecoverAsync(coordinator, runtime, root!, recoveryToken),
                                delivery, options.Server, logger, token);
                            await StartPendingReplacementAsync(journal, runtime, root!, stateDirectory!, options.UpdaterVersion, token);
                        }
                    }
                    finally { serial.Release(); }
                }

                using CancellationTokenSource pollStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                Task polling = PollAsync(credentialStore, central, options.Server, options.DeviceId, HandleAsync, logger, pollStop.Token);
                Task inventory = ServeWindowsInventoryAsync(options, pollStop.Token);
                Task watchdog = MonitorAsync(new(stateDirectory!, runtime, journal, serial, clock), stateDirectory!,
                    options.DeviceId, credentialStore, pollStop.Token);
                try
                {
                    await RunListenerAsync(listener, HandleAsync, (_, _) => Task.FromResult(true), logger, stoppingToken);
                }
                finally
                {
                    await pollStop.CancelAsync();
                    await Task.WhenAll(polling, inventory, watchdog);
                }
                if (!stoppingToken.IsCancellationRequested) lifetime.StopApplication();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                logger.LogError("Updater listener stopped: {ErrorType}.", error.GetType().Name);
                lifetime.StopApplication();
            }
        }
    }

    private async Task MonitorAsync(AgentWatchdog watchdog, string directory, Guid deviceId,
        MachineCredentialStore credentials, CancellationToken token)
    {
        Guid owner = default;
        IncidentSpool? spool = null;
        bool captureFailed = false;
        async Task CaptureAsync(Observation observation)
        {
            try
            {
                MachineCredentialStore.Credentials? saved = await credentials.ReadCandidatesAsync(token);
                if (!UpdateHandoff.TryGetAgentId(saved?.Current, out Guid id)) return;
                if (id != owner)
                {
                    spool = new(directory, deviceId, id);
                    owner = id;
                }
                await spool!.ObserveAsync(observation, token);
                captureFailed = false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                // A damaged or full diagnostics directory must never disable service recovery.
                if (!captureFailed) logger.LogWarning("Agent evidence unavailable: {Type}.", error.GetType().Name);
                captureFailed = true;
            }
        }
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(10));
        (AgentCondition Condition, bool Paused)? previous = null;
        bool unavailable = false;
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    Observation observation = await watchdog.CheckAsync(token, CaptureAsync);
                    if (!observation.RestartRequested) await CaptureAsync(observation);
                    if (observation.RestartRequested)
                        logger.LogWarning("Agent recovery attempted: {Condition}, attempt {Attempt}.", observation.Condition, observation.Attempts);
                    if (observation.Paused && previous?.Paused != true)
                        logger.LogError("Automatic Agent recovery paused after repeated failures.");
                    if (previous?.Condition != observation.Condition && observation.Condition != AgentCondition.Maintenance)
                        logger.LogInformation("Agent service observation: {Condition}.", observation.Condition);
                    previous = (observation.Condition, observation.Paused);
                    unavailable = false;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    if (!unavailable) logger.LogWarning("Agent watchdog unavailable: {Type}.", error.GetType().Name);
                    unavailable = true;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ServeWindowsInventoryAsync(Settings settings, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return;
        SecurityIdentifier sid = new(settings.AgentSid!);
        await Task.WhenAll(ServeAsync("Windows Update", (agent, ct) => WindowsInventoryListener.RunAsync(agent, ct,
                failure => logger.LogWarning("Windows Update inventory failed. {Diagnostic}", failure))),
            ServeAsync("Performance counters", WindowsInventoryListener.RunPerformanceAsync),
            ServeAsync("Hyper-V", WindowsInventoryListener.RunHyperVAsync));

        async Task ServeAsync(string name, Func<SecurityIdentifier, CancellationToken, Task> serve)
        {
            try { await serve(sid, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                logger.LogWarning(error, "{Name} inventory is unavailable. Agent updates remain active.", name);
            }
        }
    }

    private Guid? checkedDependencies;

    // The first update from an older installation is applied by the OLD Updater.
    // The replacement must also verify dependencies when it resumes that journal.
    private async Task CheckDependenciesAsync(UpdateState state, string root, CancellationToken token)
    {
        if (checkedDependencies == state.Id) return;
        checkedDependencies = state.Id;
        try
        {
            await AgentDependencies.EnsureAsync(root, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or System.Security.SecurityException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning(error, "Agent dependencies could not be prepared. The Agent remains installed.");
        }
    }

    private async Task StartPendingReplacementAsync(UpdateJournal journal, IAgentUpdateRuntime runtime, string root,
        string stateDirectory, string runningVersion, CancellationToken token)
    {
        UpdateState? state = await journal.ReadAsync(token);
        if (state is not { Phase: UpdatePhase.Succeeded }) return;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? selected = Path.GetFullPath(await runtime.GetSelectedDirectoryAsync(token));
        string? target = Path.GetFullPath(state.TargetDirectory);
        string? staging = Path.GetFullPath(Path.Combine(root, "staging"));
        if (!string.Equals(selected, target, comparison) || !string.Equals(Path.GetDirectoryName(target), staging, comparison) ||
            !Guid.TryParseExact(Path.GetFileName(target), "N", out Guid targetId) || targetId.Version != 7)
            throw new InvalidDataException("The pending Updater does not belong to the selected Agent.");
        string? source = Path.Combine(target, "updater");
        if (state.PendingUpdaterDirectory is null)
        {
            await CheckDependenciesAsync(state, root, token);
            if (Directory.Exists(source) && (File.GetAttributes(source) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(source, recursive: true);
            return;
        }
        if (!string.Equals(Path.GetFullPath(state.PendingUpdaterDirectory), source, comparison))
            throw new InvalidDataException("The pending Updater does not belong to the selected Agent.");
        string? candidate = InstalledAgentVersion.ReadUpdater(source);
        if (!NuGetVersion.TryParse(runningVersion, out NuGetVersion? running) || !NuGetVersion.TryParse(candidate, out NuGetVersion? replacement))
            throw new InvalidDataException("The Updater version is invalid.");
        if (running >= replacement)
        {
            await journal.WriteAsync(state with { PendingUpdaterDirectory = null }, token);
            await CheckDependenciesAsync(state, root, token);
            if (Directory.Exists(source) && (File.GetAttributes(source) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(source, recursive: true);
            return;
        }
        string statusPath = Path.Combine(stateDirectory, "updater-replacement.status");
        string? recorded = File.Exists(statusPath) ? (await File.ReadAllTextAsync(statusPath, token)).Trim() : null;
        if (recorded is not null &&
            (recorded == $"{state.Id:N} started" || recorded.StartsWith($"{state.Id:N} failed", StringComparison.Ordinal)))
        {
            logger.LogWarning("Updater replacement remains {Status}; inspect the local replacement status.", recorded.StartsWith($"{state.Id:N} failed", StringComparison.Ordinal) ? "failed" : "in progress");
            return;
        }
        await UpdaterReplacementLauncher.LaunchAsync(state, root, stateDirectory, token);
        logger.LogInformation("Updater replacement was handed to the operating system.");
    }

    internal static async Task PollAsync(MachineCredentialStore credentials, CentralAssignmentClient central, Uri server, Guid deviceId,
        Func<UpdateHandoff, CancellationToken, Task> handle, ILogger logger, CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try
                {
                    MachineCredentialStore.Credentials? saved = await credentials.ReadCandidatesAsync(token);
                    if (saved is null) continue;
                    string? credential = saved.Current;
                    CurrentAssignment? current = await central.GetCurrentAsync(server, deviceId, credential, token);
                    if (current.Status == CurrentAssignmentStatus.Unauthorized && saved.Pending is not null)
                    {
                        credential = saved.Pending;
                        current = await central.GetCurrentAsync(server, deviceId, credential, token);
                    }
                    if (current.Status == CurrentAssignmentStatus.Available && current.Target is { } target)
                        await handle(new UpdateHandoff { UpdateId = target.UpdateId, Credential = credential }, token);
                    else if (current.Status == CurrentAssignmentStatus.Changed)
                        await handle(new UpdateHandoff { SyncOnly = true, Credential = credential }, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { logger.LogWarning("Updater polling failed: {ErrorType}.", error.GetType().Name); }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<bool> RecoverAsync(UpdateCoordinator coordinator, IAgentUpdateRuntime runtime, string root, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                UpdateState? state = await coordinator.RecoverAsync(token);
                try
                {
                    if (state?.Phase != UpdatePhase.Succeeded)
                        PreparedPackageCleanup.RemoveUnreferenced(state, root, await runtime.GetSelectedDirectoryAsync(token));
                    if (state is null) return true;
                    PreparedPackageCleanup.RemoveRolledBack(state, root);
                    PreparedPackageCleanup.RemoveRetainedFailures(state, root);
                    if (state.Phase == UpdatePhase.Succeeded && state.RetainedFailedDirectories is { Count: > 0 })
                    {
                        state = state with { RetainedFailedDirectories = null };
                        await new UpdateJournal(stateDirectory: configuration["Vigiloom:Updater:StateDirectory"]!).WriteAsync(state, token);
                    }
                    if (state.Phase == UpdatePhase.Succeeded)
                        PreparedPackageCleanup.RemoveSuperseded(state, root, await runtime.GetSelectedDirectoryAsync(token));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    // Disk cleanup is not required to keep the current Agent running.
                    logger.LogWarning("Updater could not remove old package files: {ErrorType}.", error.GetType().Name);
                }
                if (state is null) return true;
                LogUpdatePhase(state.Id, state.Phase);
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
            catch (Exception error)
            {
                logger.LogError("Updater could not read or recover its journal: {ErrorType}.", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(30), token);
        }
        return false;
    }

    internal static async Task<bool> RecoverAndDeliverAsync(UpdateHandoff request, Func<CancellationToken, Task<bool>> recover,
        UpdateResultDelivery delivery, Uri server, ILogger logger, CancellationToken token)
    {
        bool recovered = await recover(token);
        try { await delivery.FlushAsync(server, request.Credential, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Updater could not deliver recovery results: {ErrorType}.", error.GetType().Name);
        }
        return recovered;
    }

    internal static async Task RunListenerAsync(ILocalUpdateListener listener,
        Func<UpdateHandoff, CancellationToken, Task> process, Func<UpdateHandoff, CancellationToken, Task<bool>> recover,
        ILogger logger, CancellationToken stoppingToken)
    {
        using CancellationTokenSource shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task accepting = listener.RunAsync(shutdown.Token);
        try
        {
            await foreach (UpdateHandoff? request in listener.Requests.ReadAllAsync(stoppingToken))
            {
                try { await process(request, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception error) { logger.LogWarning("Updater request failed: {ErrorType}.", error.GetType().Name); }
                // Recover immediately, even when the stopped Agent cannot send another request.
                if (!await recover(request, stoppingToken)) break;
            }
        }
        finally
        {
            await shutdown.CancelAsync();
            try { await accepting; }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    private bool TryGetConfiguration(string stateDirectory, out Settings? settings)
    {
        settings = null;
        string? baseUrl = configuration["Vigiloom:Updater:Server"];
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? server) || !Vigiloom.BuildingBlocks.Networking.ServerConnection.IsHttp(server) ||
            server.UserInfo.Length != 0 || server.Query.Length != 0 || server.Fragment.Length != 0 ||
            !Guid.TryParse(configuration["Vigiloom:Updater:DeviceId"], out Guid deviceId) || deviceId.Version != 7)
            return false;
        string? rid = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "linux-x64" :
            OperatingSystem.IsWindows() ? RuntimeInformation.ProcessArchitecture switch
            { Architecture.X64 => "win-x64", Architecture.X86 => "win-x86", _ => null } : null;
        string? version = typeof(UpdaterHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        if (rid is null || string.IsNullOrWhiteSpace(version)) return false;
        string? socketDirectory = configuration["Vigiloom:Updater:IpcDirectory"];
        string? agentSid = configuration["Vigiloom:Updater:AgentSid"];
        if (OperatingSystem.IsLinux() && (!IsAbsoluteDirectory(socketDirectory) ||
            !uint.TryParse(configuration["Vigiloom:Updater:AgentUid"], out _) ||
            !uint.TryParse(configuration["Vigiloom:Updater:AgentGroupId"], out _))) return false;
        if (OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(agentSid)) return false;
        settings = new(server, deviceId, rid, version, Path.Combine(stateDirectory, "cache"), socketDirectory, agentSid,
            configuration["Vigiloom:Updater:AgentUid"], configuration["Vigiloom:Updater:AgentGroupId"]);
        return true;
    }

    private static ILocalUpdateListener CreateListener(Settings settings, Func<UpdateHandoff, CancellationToken, Task<bool>> stageCredential)
    {
        if (OperatingSystem.IsWindows()) return new WindowsUpdateListener(new SecurityIdentifier(settings.AgentSid!), stageCredential);
        if (OperatingSystem.IsLinux()) return LinuxUpdateListener.Create(settings.SocketDirectory!,
            uint.Parse(settings.AgentUid!), uint.Parse(settings.AgentGroupId!), stageCredential);
        throw new PlatformNotSupportedException();
    }

    private static bool IsAbsoluteDirectory(string? path) => !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) && !string.Equals(Path.GetFullPath(path), Path.GetPathRoot(path),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record Settings(Uri Server, Guid DeviceId, string RuntimeIdentifier, string UpdaterVersion,
        string CacheDirectory, string? SocketDirectory, string? AgentSid, string? AgentUid, string? AgentGroupId);
}
