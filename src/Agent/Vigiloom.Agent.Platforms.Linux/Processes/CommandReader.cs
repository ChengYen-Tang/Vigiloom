using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Vigiloom.Agent.Core.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Processes;

/// <summary>Runs a fixed executable without a shell and bounds its output and lifetime.</summary>
internal static class CommandReader
{
    private const int MaximumCharacters = 4 * 1024 * 1024;

    internal static async Task<(InventoryReadStatus Status, string Output)> ReadAsync(string path, string[] arguments, CancellationToken token, bool classifyAccess = false)
    {
        if (!File.Exists(path)) return (InventoryReadStatus.Unsupported, "");
        ProcessStartInfo? start = new(path)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        foreach (string? argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["LC_ALL"] = "C";
        start.Environment["SYSTEMD_COLORS"] = "0";
        start.Environment["SYSTEMD_PAGER"] = "cat";
        using Process process = new() { StartInfo = start };
        bool started = false;
        Task<bool>? errors = null;
        try
        {
            if (!process.Start()) return (InventoryReadStatus.Error, "");
            started = true;
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            errors = DrainErrorsAsync(process.StandardError, classifyAccess, deadline.Token);
            StringBuilder output = new();
            char[] buffer = new char[4096];
            bool truncated = false;
            while (true)
            {
                int count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), deadline.Token);
                if (count == 0) break;
                if (count > MaximumCharacters - output.Length) { truncated = true; break; }
                output.Append(buffer, 0, count);
            }
            if (truncated) Stop(process);
            await process.WaitForExitAsync(deadline.Token);
            bool denied = await errors;
            if (denied && process.ExitCode != 0) return (InventoryReadStatus.PermissionDenied, "");
            if (!truncated && process.ExitCode != 0) return (InventoryReadStatus.Error, "");
            return (truncated ? InventoryReadStatus.Partial : InventoryReadStatus.Complete, output.ToString());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (InventoryReadStatus.Error, ""); }
        catch (UnauthorizedAccessException) { return (InventoryReadStatus.PermissionDenied, ""); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 13) { return (InventoryReadStatus.PermissionDenied, ""); }
        catch (Exception ex) when (ex is IOException or Win32Exception or DecoderFallbackException) { return (InventoryReadStatus.Error, ""); }
        finally
        {
            if (started)
            {
                Stop(process);
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanup.Token);
                if (errors is not null)
                {
                    try { await errors.WaitAsync(cleanup.Token); }
                    catch (OperationCanceledException) when (errors.IsCanceled) { }
                    catch (IOException) when (errors.IsFaulted) { }
                }
            }
        }
    }

    private static async Task<bool> DrainErrorsAsync(StreamReader reader, bool classify, CancellationToken token)
    {
        if (!classify)
        {
            await reader.BaseStream.CopyToAsync(Stream.Null, token);
            return false;
        }
        char[] buffer = new char[4096];
        int length = await reader.ReadBlockAsync(buffer, token);
        await reader.BaseStream.CopyToAsync(Stream.Null, token);
        string text = new(buffer, 0, length);
        return text.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("not authorized", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("authentication failed", StringComparison.OrdinalIgnoreCase);
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
    }
}
