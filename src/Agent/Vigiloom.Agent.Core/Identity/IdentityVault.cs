using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Vigiloom.Agent.Core.Identity;

/// <summary>A per-service-account identity store with an exclusive process lease.</summary>
public sealed class IdentityVault(string directory)
{
    private const int MaximumBytes = 16384;
    private const int MaximumLogSettingsBytes = 512 * 1024;
    private const int MaximumIntegritySettingsBytes = 2 * 1024 * 1024;
    private static readonly UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly string directory = Path.IsPathFullyQualified(directory) && Path.GetPathRoot(directory) != directory
        ? Path.GetFullPath(directory) : throw new ArgumentException("A non-root absolute state directory is required.", nameof(directory));

    public string StateDirectory => directory;

    public Session Acquire()
    {
        SafeFileHandle? directoryGuard = PrepareDirectory(directory);
        try
        {
            string lockPath = Path.Combine(directory, "identity.lock");
            RejectLink(lockPath);
            FileStreamOptions? options = new() { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            FileStream stream = new(lockPath, options);
            try
            {
                if (OperatingSystem.IsLinux()) ValidateUnixFile(lockPath);
                return new Session(directory, stream, directoryGuard);
            }
            catch { stream.Dispose(); throw; }
        }
        catch { directoryGuard?.Dispose(); throw; }
    }

    /// <summary>Allow one running settings synchronizer for an Agent state directory.</summary>
    public IAsyncDisposable AcquireSettingsOwnership() => AcquireWorkerOwnership("settings.lock");

    /// <summary>Allow one host log producer for an Agent state directory.</summary>
    public IAsyncDisposable AcquireLogOwnership() => AcquireWorkerOwnership("logs.lock");

    /// <summary>Allow one inventory producer to sequence complete source generations.</summary>
    public IAsyncDisposable AcquireInventoryOwnership() => AcquireWorkerOwnership("inventory.lock");

    /// <summary>Allow one producer to sequence integrity generations for this Agent.</summary>
    public IAsyncDisposable AcquireIntegrityOwnership() => AcquireWorkerOwnership("integrity.lock");

    /// <summary>Allow one baseline producer for an Agent state directory.</summary>
    public IAsyncDisposable AcquireBaselineOwnership() => AcquireWorkerOwnership("baseline.lock");

    /// <summary>Allow one YARA scan worker for an Agent state directory.</summary>
    public IAsyncDisposable AcquireYaraOwnership() => AcquireWorkerOwnership("yara.lock");

    /// <summary>Allow one metric producer for an Agent state directory.</summary>
    public MetricOwnership AcquireMetricOwnership() => new(this, AcquireWorkerOwnership("metrics.lock"));

    /// <summary>Exclusive ownership of metric production for this state directory.</summary>
    public sealed class MetricOwnership : IAsyncDisposable
    {
        private readonly IdentityVault vault;
        private IAsyncDisposable? lease;
        internal MetricOwnership(IdentityVault vault, IAsyncDisposable lease) => (this.vault, this.lease) = (vault, lease);
        internal bool IsHeldFor(IdentityVault candidate) => Volatile.Read(ref lease) is not null &&
            string.Equals(vault.StateDirectory, candidate.StateDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        public async ValueTask DisposeAsync()
        {
            IAsyncDisposable? current = Interlocked.Exchange(ref lease, null);
            if (current is not null) await current.DisposeAsync();
        }
    }

    private IAsyncDisposable AcquireWorkerOwnership(string fileName)
    {
        SafeFileHandle? directoryGuard = PrepareDirectory(directory);
        try
        {
            string lockPath = Path.Combine(directory, fileName);
            RejectLink(lockPath);
            FileStreamOptions? options = new() { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            FileStream stream = new(lockPath, options);
            try
            {
                if (OperatingSystem.IsLinux()) ValidateUnixFile(lockPath);
                return new SettingsOwnership(stream, directoryGuard);
            }
            catch { stream.Dispose(); throw; }
        }
        catch { directoryGuard?.Dispose(); throw; }
    }

    // Host transport operations are short, but heartbeat and batch I/O can briefly
    // contend for the same cross-process identity lease. Never hold this lease
    // while waiting for an HTTP response.
    internal async ValueTask<Session> AcquireForTransportAsync(CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return Acquire(); }
            catch (IOException) when (attempt < 6)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), token);
            }
        }
    }

    private static SafeFileHandle? PrepareDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return PrepareWindowsDirectory(path);
        else if (OperatingSystem.IsLinux()) { LinuxIdentityPaths.PrepareDirectory(path); return null; }
        else throw new PlatformNotSupportedException("The Agent identity vault supports Windows and Linux.");
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle PrepareWindowsDirectory(string path)
    {
        SecurityIdentifier? current = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("The service identity is unavailable.");
        SecurityIdentifier system = new(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        DirectorySecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(current);
        foreach (SecurityIdentifier? sid in new[] { current, system, administrators }.Distinct())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        DirectoryInfo info = security.CreateDirectory(path);
        SafeFileHandle guard = WindowsIdentityPaths.OpenDirectory(path);
        try
        {
            for (DirectoryInfo? directory = info; directory is not null; directory = directory.Parent) RejectLink(directory.FullName);
            DirectorySecurity? existing = info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            if (!existing.AreAccessRulesProtected || existing.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || owner != current)
                throw new UnauthorizedAccessException("The Agent identity directory has an unexpected owner or inherited permissions.");
            HashSet<SecurityIdentifier>? allowed = new() { current, system, administrators };
            FileSystemAccessRule[]? rules = existing.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            if (rules.Any(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference is SecurityIdentifier sid && !allowed.Contains(sid)) ||
                !rules.Any(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(current) &&
                    (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl))
                throw new UnauthorizedAccessException("The Agent identity directory grants unexpected access.");
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    [SupportedOSPlatform("linux")]
    private static void ValidateUnixFile(string path) => LinuxIdentityPaths.ValidateFile(path);

    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Agent identity paths cannot be symbolic links.");
    }

    public sealed class Session : IAsyncDisposable
    {
        private readonly string directory;
        private readonly FileStream lease;
        private readonly SafeFileHandle? directoryGuard;
        internal Session(string directory, FileStream lease, SafeFileHandle? directoryGuard) { this.directory = directory; this.lease = lease; this.directoryGuard = directoryGuard; }

        internal string DirectoryPath => directory;

        public async Task<IdentityState?> ReadAsync(CancellationToken token)
        {
            IdentityState? state = await ReadFileAsync<IdentityState>("identity.dat", token);
            if (state is not null && state.Version != 1) throw new InvalidDataException("Unsupported Agent identity state version.");
            return state;
        }

        internal Task<AgentAppliedSettings?> ReadSettingsAsync(CancellationToken token) =>
            ReadFileAsync<AgentAppliedSettings>("settings.dat", token);

        internal Task<AgentAppliedQueueCapacity?> ReadQueueCapacityAsync(CancellationToken token) =>
            ReadFileAsync<AgentAppliedQueueCapacity>("queue-capacity.dat", token);

        internal Task<AgentSavedMetricSettings?> ReadMetricSettingsAsync(CancellationToken token) =>
            ReadFileAsync<AgentSavedMetricSettings>("metric-settings.dat", token);
        internal Task<AgentSavedInventorySettings?> ReadInventorySettingsAsync(CancellationToken token) =>
            ReadFileAsync<AgentSavedInventorySettings>("inventory-settings.dat", token);
        internal Task<AgentSavedInventorySettings?> ReadExtendedInventorySettingsAsync(CancellationToken token) =>
            ReadFileAsync<AgentSavedInventorySettings>("inventory-settings-v2.dat", token);
        internal Task<AgentSavedLogSettings?> ReadLogSettingsAsync(CancellationToken token) =>
            ReadFileAsync<AgentSavedLogSettings>("log-settings.dat", token, MaximumLogSettingsBytes);
        internal Task<AgentSavedIntegritySettings?> ReadIntegritySettingsAsync(CancellationToken token) =>
            ReadFileAsync<AgentSavedIntegritySettings>("integrity-settings.dat", token, MaximumIntegritySettingsBytes);
        internal Task<AgentSavedBaselineSettings?> ReadBaselineSettingsAsync(CancellationToken token) =>
            ReadFileAsync<AgentSavedBaselineSettings>("baseline-settings.dat", token, MaximumIntegritySettingsBytes);

        private async Task<T?> ReadFileAsync<T>(string fileName, CancellationToken token, int maximumBytes = MaximumBytes) where T : class
        {
            string? path = Path.Combine(directory, fileName);
            if (!File.Exists(path)) return null;
            RejectLink(path);
            if (OperatingSystem.IsLinux()) ValidateUnixFile(path);
            await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            if (file.Length <= 0 || file.Length > maximumBytes) throw new InvalidDataException("Invalid Agent identity state size.");
            byte[] encoded = new byte[(int)file.Length];
            await file.ReadExactlyAsync(encoded, token);
            byte[]? plain = null;
            try
            {
                plain = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(encoded, null, DataProtectionScope.CurrentUser) : encoded;
                return JsonSerializer.Deserialize<T>(plain) ?? throw new InvalidDataException("Invalid Agent state.");
            }
            finally { CryptographicOperations.ZeroMemory(encoded); if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
        }

        public Task WriteAsync(IdentityState state, CancellationToken token) => WriteFileAsync("identity.dat", state, token);

        // Keep unknown fields from other Agent versions. Only the owner URL changes, never
        // embedded URLs in a snapshot, generation IDs, save tokens or the queued payloads.
        internal async Task ChangeServerAsync(IdentityState identity, string destination, CancellationToken token)
        {
            Guid agentId = identity.AgentId!.Value;
            string previous = identity.Server;
            (string Name, int Limit)[] files =
            [
                ("settings.dat", MaximumBytes), ("queue-capacity.dat", MaximumBytes),
                ("metric-settings.dat", MaximumBytes), ("inventory-settings.dat", MaximumBytes),
                ("inventory-settings-v2.dat", MaximumBytes), ("log-settings.dat", MaximumLogSettingsBytes),
                ("integrity-settings.dat", MaximumIntegritySettingsBytes), ("baseline-settings.dat", MaximumIntegritySettingsBytes)
            ];
            List<(string Name, int Limit, JsonObject Value)> changes = [];
            foreach ((string name, int limit) in files)
            {
                JsonObject? value = await ReadFileAsync<JsonObject>(name, token, limit);
                if (value is null) continue;
                if (value["AgentId"]?.GetValue<Guid>() != agentId || value["Server"]?.GetValue<string>() != previous)
                    throw new InvalidDataException("Saved settings belong to a different Agent or server.");
                changes.Add((name, limit, value));
            }

            int written = 0;
            try
            {
                foreach ((string name, int limit, JsonObject value) in changes)
                {
                    value["Server"] = destination;
                    await WriteFileAsync(name, value, token, limit);
                    written++;
                }
                identity.Server = destination;
                await WriteAsync(identity, token);
            }
            catch
            {
                identity.Server = previous;
                while (written > 0)
                {
                    (string name, int limit, JsonObject value) = changes[--written];
                    value["Server"] = previous;
                    await WriteFileAsync(name, value, CancellationToken.None, limit);
                }
                throw;
            }
        }

        internal async Task<string?> ReadBootstrapEnrollmentAsync(CancellationToken token)
        {
            string? path = Path.Combine(directory, AgentEnrollmentBootstrap.FileName);
            if (!File.Exists(path)) return null;
            RejectLink(path);
            if (OperatingSystem.IsLinux()) ValidateUnixFile(path);
            await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.None, 128, FileOptions.Asynchronous);
            if (file.Length != 84) throw new InvalidDataException("Invalid bootstrap enrollment data.");
            byte[] bytes = new byte[84];
            try
            {
                await file.ReadExactlyAsync(bytes, token);
                if (bytes.Any(value => value > 127)) throw new InvalidDataException("Invalid bootstrap enrollment data.");
                return Encoding.ASCII.GetString(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        internal void DeleteBootstrapEnrollment()
        {
            string? path = Path.Combine(directory, AgentEnrollmentBootstrap.FileName);
            if (!File.Exists(path)) return;
            RejectLink(path);
            if (OperatingSystem.IsLinux()) ValidateUnixFile(path);
            File.Delete(path);
        }

        internal Task WriteSettingsAsync(AgentAppliedSettings settings, CancellationToken token) =>
            WriteFileAsync("settings.dat", settings, token);

        internal Task WriteQueueCapacityAsync(AgentAppliedQueueCapacity settings, CancellationToken token) =>
            WriteFileAsync("queue-capacity.dat", settings, token);

        internal Task WriteMetricSettingsAsync(AgentSavedMetricSettings settings, CancellationToken token) =>
            WriteFileAsync("metric-settings.dat", settings, token);
        internal Task WriteInventorySettingsAsync(AgentSavedInventorySettings settings, CancellationToken token) =>
            WriteFileAsync("inventory-settings.dat", settings, token);
        internal Task WriteExtendedInventorySettingsAsync(AgentSavedInventorySettings settings, CancellationToken token) =>
            WriteFileAsync("inventory-settings-v2.dat", settings, token);
        internal Task WriteLogSettingsAsync(AgentSavedLogSettings settings, CancellationToken token) =>
            WriteFileAsync("log-settings.dat", settings, token, MaximumLogSettingsBytes);
        internal Task WriteIntegritySettingsAsync(AgentSavedIntegritySettings settings, CancellationToken token) =>
            WriteFileAsync("integrity-settings.dat", settings, token, MaximumIntegritySettingsBytes);
        internal Task WriteBaselineSettingsAsync(AgentSavedBaselineSettings settings, CancellationToken token) =>
            WriteFileAsync("baseline-settings.dat", settings, token, MaximumIntegritySettingsBytes);

        private async Task WriteFileAsync<T>(string fileName, T state, CancellationToken token, int maximumBytes = MaximumBytes)
        {
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(state);
            byte[]? encoded = null;
            string temp = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                encoded = OperatingSystem.IsWindows() ? ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser) : plain;
                if (encoded.Length > maximumBytes) throw new InvalidDataException("Agent identity state is too large.");
                FileStreamOptions? options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
                await using (FileStream file = new(temp, options))
                {
                    await file.WriteAsync(encoded, token);
                    await file.FlushAsync(token);
                    file.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, Path.Combine(directory, fileName), overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
                CryptographicOperations.ZeroMemory(plain);
                if (encoded is not null) CryptographicOperations.ZeroMemory(encoded);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await lease.DisposeAsync(); }
            finally { directoryGuard?.Dispose(); }
        }
    }

    private sealed class SettingsOwnership(FileStream lease, SafeFileHandle? directoryGuard) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await lease.DisposeAsync(); }
            finally { directoryGuard?.Dispose(); }
        }
    }
}
