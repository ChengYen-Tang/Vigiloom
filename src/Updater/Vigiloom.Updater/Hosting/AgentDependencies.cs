using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Vigiloom.Updater.Hosting;

internal static class AgentDependencies
{
    public static async Task EnsureAsync(string root, CancellationToken token)
    {
        string maintenance = Path.Combine(AppContext.BaseDirectory, "Maintenance");
        ProcessStartInfo start = new() { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = maintenance };
        if (OperatingSystem.IsWindows())
        {
            string tools = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))!, "Tools");
            Directory.CreateDirectory(tools);
            ConfigureTools(tools);
            // LocalAccounts is only available in native PowerShell on 64-bit Windows.
            string system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative")
                : Environment.SystemDirectory;
            start.FileName = Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe");
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(maintenance, "install-dependencies.ps1"), "-ToolsDirectory", tools,
                "-Downloader", Path.Combine(AppContext.BaseDirectory, "Vigiloom.Updater.exe"),
                "-Architecture", Environment.Is64BitProcess ? "x64" : "x86" })
                start.ArgumentList.Add(argument);
        }
        else if (OperatingSystem.IsLinux())
        {
            start.FileName = "/bin/bash";
            start.ArgumentList.Add(Path.Combine(maintenance, "install-dependencies.sh"));
            start.ArgumentList.Add(Path.Combine(root, "current"));
        }
        else return;

        using Process process = Process.Start(start) ?? throw new IOException("Could not start dependency checks.");
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Agent dependency check timed out.");
        }
        if (process.ExitCode != 0) throw new IOException($"Dependency checks failed with exit code {process.ExitCode}.");
    }

    [SupportedOSPlatform("windows")]
    private static void ConfigureTools(string tools)
    {
        using RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Vigiloom Agent", writable: true)
            ?? throw new IOException("Missing Agent service.");
        if (key.GetValue("Environment") is not string[] environment) throw new IOException("Missing Agent environment.");
        const string prefix = "Vigiloom__Agent__ToolsDirectory=";
        if (!environment.Any(entry => entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            key.SetValue("Environment", (string[])[.. environment, prefix + tools], RegistryValueKind.MultiString);
    }
}
