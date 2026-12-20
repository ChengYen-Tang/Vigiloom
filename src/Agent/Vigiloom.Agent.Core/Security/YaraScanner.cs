using System.Diagnostics;
using System.Text;

namespace Vigiloom.Agent.Core.Security;

public enum YaraScanStatus { Completed, FileTooLarge, TimedOut, Unavailable, Failed }

public sealed record YaraScanResult(YaraScanStatus Status, string Output, string Error, bool OutputTruncated,
    TimeSpan? CpuTime = null, long InputBytes = 0, bool Started = false, string? EngineVersion = null);

/// <summary>Runs the installed YARA engine on a file, a directory, or only the changed files in a scope.</summary>
public static class YaraScanner
{
    private const int OutputLimit = 64 * 1024;

    public static async Task<YaraScanResult> ScanAsync(string executable, string rules, string file,
        long maximumBytes, TimeSpan timeout, CancellationToken cancellationToken, bool directory = false, string[]? changedKeys = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(rules);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        if (maximumBytes <= 0 || timeout < TimeSpan.FromSeconds(1) || timeout > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        string? manifest = null;
        try
        {
            string targetPath = Path.GetFullPath(file);
            string rulePath = Path.GetFullPath(rules);
            long fileBytes = 0;
            int skipped = 0;
            if (directory)
            {
                if (!Directory.Exists(targetPath) || YaraTargets.Linked(targetPath))
                    return new(YaraScanStatus.Unavailable, "", "A local directory without links is required.", false);
                if (changedKeys is not null)
                {
                    manifest = rulePath + ".list";
                    (fileBytes, skipped) = await YaraTargets.WriteAsync(targetPath, changedKeys, maximumBytes, manifest, cancellationToken);
                    if (changedKeys.Length == skipped) return new(YaraScanStatus.Unavailable, "", "No changed files remain readable within the size limit.", false);
                    targetPath = manifest;
                }
            }
            else
            {
                FileInfo target = new(targetPath);
                if (changedKeys is not null || !target.Exists || YaraTargets.Linked(targetPath))
                    return new(YaraScanStatus.Unavailable, "", "File not found or linked.", false);
                fileBytes = target.Length;
                if (fileBytes > maximumBytes) return new(YaraScanStatus.FileTooLarge, "", "", false);
            }
            string? engineVersion = await ReadVersionAsync(executable, cancellationToken);
            ProcessStartInfo start = new(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add("--no-follow-symlinks");
            // The Agent owns the deadline; leave the engine a little longer so its own timeout
            // cannot be mistaken for an ordinary scan failure at the same instant.
            start.ArgumentList.Add("--timeout=" + (Math.Ceiling(timeout.TotalSeconds) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (directory)
            {
                start.ArgumentList.Add(manifest is null ? "--recursive" : "--scan-list");
                start.ArgumentList.Add("--threads=1");
                start.ArgumentList.Add("--skip-larger=" + maximumBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            start.ArgumentList.Add(rulePath);
            start.ArgumentList.Add(targetPath);
            using Process? process = Process.Start(start);
            if (process is null) return new(YaraScanStatus.Unavailable, "", "YARA could not start.", false);
            Task<(string Text, bool Truncated)> output = ReadAsync(process.StandardOutput);
            Task<(string Text, bool Truncated)> error = ReadAsync(process.StandardError);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                cancellationToken.ThrowIfCancellationRequested();
                return new(YaraScanStatus.TimedOut, "", "", false, CpuTime(process), fileBytes, true, engineVersion);
            }
            (string Text, bool Truncated) stdout = await output;
            (string Text, bool Truncated) stderr = await error;
            if (skipped > 0)
            {
                string detail = $"Skipped {skipped} changed files (missing, linked, or too large).\n" + stderr.Text;
                stderr = detail.Length > OutputLimit ? (detail[..OutputLimit], true) : (detail, stderr.Truncated);
            }
            return new(process.ExitCode == 0 ? YaraScanStatus.Completed : YaraScanStatus.Failed,
                stdout.Text, stderr.Text, stdout.Truncated || stderr.Truncated, CpuTime(process), fileBytes, true, engineVersion);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return new(YaraScanStatus.Unavailable, "", exception.Message, false);
        }
        finally
        {
            if (manifest is not null) File.Delete(manifest);
        }
    }

    public static async Task<string?> ReadVersionAsync(string executable, CancellationToken token)
    {
        try
        {
            ProcessStartInfo start = new(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add("--version");
            using Process? process = Process.Start(start);
            if (process is null) return null;
            Task<(string Text, bool Truncated)> output = ReadAsync(process.StandardOutput);
            Task<(string Text, bool Truncated)> error = ReadAsync(process.StandardError);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                token.ThrowIfCancellationRequested();
                return null;
            }
            (string Text, bool Truncated) stdout = await output;
            await error;
            string? value = stdout.Text.Trim();
            return process.ExitCode == 0 && !stdout.Truncated && value.Length is > 0 and <= 64 && !value.Any(char.IsControl) ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static TimeSpan? CpuTime(Process process)
    {
        try { return process.TotalProcessorTime; }
        catch (InvalidOperationException) { return null; }
    }

    private static async Task<(string Text, bool Truncated)> ReadAsync(StreamReader reader)
    {
        char[] buffer = new char[4096];
        StringBuilder result = new();
        bool truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            int remaining = OutputLimit - result.Length;
            if (remaining > 0) result.Append(buffer, 0, Math.Min(remaining, count));
            if (count > remaining) truncated = true;
        }
        return (result.ToString(), truncated);
    }
}
