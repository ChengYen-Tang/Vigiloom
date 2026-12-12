using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Win32.SafeHandles;
using Vigiloom.Agent.Core.Integrity;
using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Agent.Platforms.Windows.Integrity;

/// <summary>Bounded, handle-relative collection without following reparse points.</summary>
[SupportedOSPlatform("windows")]
public static class FileScopeReader
{
    public static async Task<IntegrityReadResult> ReadAsync(IntegrityScope scope, CancellationToken token)
    {
        if (!scope.IsValid() || scope.Kind != IntegrityScopeKind.Directory) throw new ArgumentException("Invalid file scope.", nameof(scope));
        SafeFileHandle root;
        try { root = WindowsFiles.OpenScope(scope.Root); }
        catch (PlatformNotSupportedException) { return new(IntegrityScanOutcome.Unsupported, [], false); }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException or ArgumentException)
        { return new(ex is UnauthorizedAccessException || ex is Win32Exception { NativeErrorCode: 5 } ? IntegrityScanOutcome.PermissionDenied : IntegrityScanOutcome.Error, [], false); }
        using (root)
        {
            Scan scan = new(scope, root);
            return await scan.RunAsync(token);
        }
    }

    private sealed class Scan(IntegrityScope scope, SafeFileHandle root)
    {
        private readonly Matcher matcher = CreateMatcher(scope);
        private readonly List<IntegrityItem> items = [];
        private readonly List<(string[] Parts, WindowsFiles.Stamp Stamp)> directories = [];
        private readonly byte[] buffer = new byte[32 * 1024];
        private IntegrityPartialReason reasons;
        private int visited;
        private long bytesRead;

        public async Task<IntegrityReadResult> RunAsync(CancellationToken token)
        {
            WindowsFiles.Stamp initial = WindowsFiles.ReadStamp(root);
            await ReadDirectoryAsync(root, [], 0, initial, token);
            try
            {
                using SafeFileHandle reopened = WindowsFiles.OpenScope(scope.Root);
                if (WindowsFiles.ReadStamp(reopened) != initial) reasons |= IntegrityPartialReason.ChangedDuringScan;
                foreach ((string[] parts, WindowsFiles.Stamp stamp) in directories)
                {
                    token.ThrowIfCancellationRequested();
                    if (!MatchesDirectory(parts, stamp)) reasons |= IntegrityPartialReason.ChangedDuringScan;
                }
            }
            catch (Exception ex) when (IsReadError(ex)) { reasons |= Reason(ex); }
            return new(reasons == 0 ? IntegrityScanOutcome.Complete : IntegrityScanOutcome.Partial, items, false,
                reasons == 0 ? null : reasons);
        }

        private async Task ReadDirectoryAsync(SafeFileHandle directory, string[] parts, int depth, WindowsFiles.Stamp initial, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                directories.Add((parts, initial));
                (string Digest, string Owner) security = WindowsFiles.ReadSecurity(directory);
                if (!Add(new(IntegrityKey.Create(IntegrityItemKind.Directory, parts), IntegrityItemKind.Directory,
                    SecurityDigest: security.Digest, Owner: security.Owner))) return;
                bool restart = true;
                while (visited <= scope.MaximumEntries && WindowsFiles.ReadNames(directory, buffer, restart) is { } names)
                {
                    restart = false;
                    foreach (string? name in names)
                    {
                        token.ThrowIfCancellationRequested();
                        if (++visited > scope.MaximumEntries) { reasons |= IntegrityPartialReason.LimitReached; break; }
                        string[]? childParts = parts.Append(name).ToArray();
                        if (!matcher.Match(string.Join('/', childParts)).HasMatches) continue;
                        try
                        {
                            using SafeFileHandle child = WindowsFiles.OpenChild(directory, name);
                            WindowsFiles.Stamp stamp = WindowsFiles.ReadStamp(child);
                            if ((stamp.Attributes & WindowsFiles.ReparsePoint) != 0) continue;
                            if (stamp.Volume != initial.Volume) { reasons |= IntegrityPartialReason.SourceUnavailable; continue; }
                            if ((stamp.Attributes & WindowsFiles.Directory) != 0)
                            {
                                if (depth >= scope.MaximumDepth) reasons |= IntegrityPartialReason.LimitReached;
                                else await ReadDirectoryAsync(child, childParts, depth + 1, stamp, token);
                                continue;
                            }
                            if (stamp.Size > (ulong)scope.MaximumFileBytes || stamp.Size > (ulong)Math.Max(0, scope.MaximumScanBytes - bytesRead))
                            { reasons |= IntegrityPartialReason.LimitReached; continue; }
                            (string Digest, string Owner) fileSecurity = WindowsFiles.ReadSecurity(child);
                            await using FileStream stream = new(child, FileAccess.Read, 64 * 1024, isAsync: false);
                            (byte[]? Digest, long BytesRead) hash = await IntegrityHash.FileAsync(stream, (long)stamp.Size, token);
                            bytesRead += hash.BytesRead;
                            if (hash.Digest is null || hash.BytesRead != (long)stamp.Size || WindowsFiles.ReadStamp(child) != stamp)
                            { reasons |= IntegrityPartialReason.ChangedDuringScan; continue; }
                            if (!Add(new(IntegrityKey.Create(IntegrityItemKind.File, childParts), IntegrityItemKind.File,
                                Convert.ToHexStringLower(hash.Digest), fileSecurity.Digest, fileSecurity.Owner))) break;
                        }
                        catch (Exception ex) when (IsReadError(ex)) { reasons |= Reason(ex); }
                    }
                }
                if (WindowsFiles.ReadStamp(directory) != initial) reasons |= IntegrityPartialReason.ChangedDuringScan;
            }
            catch (Exception ex) when (IsReadError(ex)) { reasons |= Reason(ex); }
        }

        private bool MatchesDirectory(string[] parts, WindowsFiles.Stamp expected)
        {
            SafeFileHandle? previous = null;
            try
            {
                SafeFileHandle? parent = root;
                foreach (string? part in parts)
                {
                    SafeFileHandle child = WindowsFiles.OpenChild(parent, part);
                    previous?.Dispose();
                    previous = child;
                    parent = child;
                    WindowsFiles.Stamp stamp = WindowsFiles.ReadStamp(child);
                    if ((stamp.Attributes & (WindowsFiles.Directory | WindowsFiles.ReparsePoint)) != WindowsFiles.Directory || stamp.Volume != expected.Volume)
                        return false;
                }
                return WindowsFiles.ReadStamp(parent) == expected;
            }
            finally { previous?.Dispose(); }
        }

        private bool Add(IntegrityItem item)
        {
            if (items.Count >= scope.MaximumEntries) { reasons |= IntegrityPartialReason.LimitReached; return false; }
            items.Add(item);
            return true;
        }

        private static Matcher CreateMatcher(IntegrityScope policy)
        {
            Matcher result = new(StringComparison.OrdinalIgnoreCase);
            result.AddInclude("**/*");
            foreach (string? exclusion in policy.Exclusions) result.AddExclude(exclusion);
            return result;
        }
        private static bool IsReadError(Exception ex) => ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or DecoderFallbackException;
        private static IntegrityPartialReason Reason(Exception ex) => ex switch
        {
            UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } => IntegrityPartialReason.AccessDenied,
            Win32Exception { NativeErrorCode: 2 or 3 or 32 or 33 or 4390 } => IntegrityPartialReason.ChangedDuringScan,
            _ => IntegrityPartialReason.Other
        };
    }
}
