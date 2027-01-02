using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Serialization;
using Microsoft.CSharp.RuntimeBinder;

namespace Vigiloom.BuildingBlocks.Windows;

public enum WindowsScanStatus { Error, PermissionDenied, Partial }

public sealed record WindowsUpdateScan(WindowsScanStatus Status, IReadOnlyList<WindowsUpdateObservation> Items)
{
    // Both ends reject unknown pipe fields. Only the process that saw the error logs it.
    [JsonIgnore]
    public WindowsUpdateFailure? Failure { get; init; }

    public const string PipeName = "Vigiloom.Updater.WindowsUpdateInventory";
    // WUA permits up to eight million characters here, including JSON-escaped titles.
    public const int MaximumBytes = 64 * 1024 * 1024;
}

/// <summary>A WUA cache observation, not proof that the cache contains every relevant update.</summary>
public sealed record WindowsUpdateObservation(Guid UpdateId, int Revision, string Title, bool Installed,
    bool RebootRequired, IReadOnlyList<string> Cves, IReadOnlyList<string> KnowledgeBaseIds,
    int? ServerSelection = null, Guid? ServiceId = null, IReadOnlyList<string>? SupersededUpdateIds = null);

/// <summary>Reads local WUA metadata without modifying update settings or installing updates.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsUpdateReader
{
    private const int MaximumUpdates = 20_000;
    private const int MaximumReferences = 5_000;
    private const int MaximumText = 2_048;
    private const int MaximumTotalReferences = 100_000;
    private const int MaximumTotalCharacters = 8_000_000;
    private static readonly SemaphoreSlim SearchGate = new(1, 1);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(30);

    public static Task<WindowsUpdateScan> ReadAsync(CancellationToken token) =>
        RunBoundedAsync(ReadCoreAsync, SearchTimeout, SearchGate, token);

    internal static async Task<WindowsUpdateScan> RunBoundedAsync(
        Func<Attempt, CancellationToken, Task<WindowsUpdateScan>> read, TimeSpan timeout,
        SemaphoreSlim gate, CancellationToken token)
    {
        Attempt attempt = new();
        if (!await gate.WaitAsync(timeout, token).ConfigureAwait(false)) return attempt.Fail("Timeout");
        attempt.Stage = "StartWorker";
        CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        CancellationToken deadlineToken = deadline.Token;
        Task<WindowsUpdateScan> operation = Task.Run(() => read(attempt, deadlineToken), CancellationToken.None);
        _ = operation.ContinueWith(static (completed, state) =>
        {
            _ = completed.Exception; // Observe errors even if the caller has already timed out.
            (CancellationTokenSource source, SemaphoreSlim lockGate) = ((CancellationTokenSource, SemaphoreSlim))state!;
            source.Dispose();
            lockGate.Release();
        }, (deadline, gate), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try { return await operation.WaitAsync(deadlineToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return attempt.Fail("Timeout"); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or RuntimeBinderException or InvalidCastException)
        {
            token.ThrowIfCancellationRequested();
            if (deadlineToken.IsCancellationRequested) return attempt.Fail("Timeout", hResult: ex.HResult);
            WindowsScanStatus status = ex is UnauthorizedAccessException or COMException { HResult: unchecked((int)0x80070005) }
                ? WindowsScanStatus.PermissionDenied : WindowsScanStatus.Error;
            return attempt.Fail(ex.GetType().Name, status, ex.HResult);
        }
    }

    internal sealed class Attempt
    {
        private readonly long started = Stopwatch.GetTimestamp();
        // The caller may time out while the native worker is still running.
        internal volatile string Stage = "WaitForPreviousSearch";

        internal WindowsUpdateScan Fail(string reason, WindowsScanStatus status = WindowsScanStatus.Error, int? hResult = null, int? resultCode = null) =>
            new(status, []) { Failure = new(Stage, reason, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, hResult, resultCode) };
    }

    private static async Task<WindowsUpdateScan> ReadCoreAsync(Attempt attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        object? session = null, searcher = null, job = null, result = null, updates = null;
        SearchCallback callback = new();
        bool started = false;
        try
        {
            attempt.Stage = "CreateSession";
            session = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session", throwOnError: true)!)!;
            attempt.Stage = "ConfigureSearcher";
            searcher = ((dynamic)session).CreateUpdateSearcher();
            ((dynamic)searcher).Online = false;
            ((dynamic)searcher).IncludePotentiallySupersededUpdates = true;
            int serverSelection = (int)((dynamic)searcher).ServerSelection;
            if (serverSelection is < 0 or > 3) return new(WindowsScanStatus.Partial, []);
            string? rawServiceId = (string?)((dynamic)searcher).ServiceID;
            Guid? serviceId = Guid.TryParse(rawServiceId, out Guid parsedServiceId) ? parsedServiceId : null;
            token.ThrowIfCancellationRequested();
            // WUA permits OR only at the top level; both observations still come from an incomplete offline cache.
            attempt.Stage = "BeginSearch";
            job = ((dynamic)searcher).BeginSearch("(IsInstalled=1 and Type='Software') or (IsInstalled=0 and Type='Software')", callback, null);
            started = true;
            attempt.Stage = "WaitForSearch";
            using CancellationTokenRegistration registration = token.Register(static state =>
            {
                try { ((dynamic)state!).RequestAbort(); }
                catch (COMException) { /* EndSearch still owns completion and cleanup. */ }
            }, job);
            // The callback can run before BeginSearch returns. Always finish the native job before release.
            await callback.Done.Task.ConfigureAwait(false);
            attempt.Stage = "EndSearch";
            result = ((dynamic)searcher).EndSearch((dynamic)job);
            token.ThrowIfCancellationRequested();
            int resultCode = (int)((dynamic)result).ResultCode;
            if (resultCode != 2) return attempt.Fail("SearchResult", resultCode: resultCode);
            attempt.Stage = "ReadUpdates";
            updates = ((dynamic)result).Updates;
            int count = (int)((dynamic)updates).Count;
            if (count < 0 || count > MaximumUpdates) return new(WindowsScanStatus.Partial, []);
            List<WindowsUpdateObservation> items = new(count);
            int totalReferences = 0;
            int totalCharacters = 0;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                object? update = null, identity = null, cves = null, kbs = null, superseded = null;
                try
                {
                    update = ((dynamic)updates).Item(i);
                    identity = ((dynamic)update).Identity;
                    cves = ((dynamic)update).CveIDs;
                    kbs = ((dynamic)update).KBArticleIDs;
                    superseded = ((dynamic)update).SupersededUpdateIDs;
                    if (!Guid.TryParse((string)((dynamic)identity).UpdateID, out Guid id) || id == Guid.Empty ||
                        (int)((dynamic)identity).RevisionNumber is not > 0 ||
                        (string)((dynamic)update).Title is not { Length: > 0 and <= MaximumText } title ||
                        title.Any(char.IsControl) || (totalCharacters += title.Length) > MaximumTotalCharacters ||
                        !TryReadStrings(cves, ref totalReferences, ref totalCharacters, token, out IReadOnlyList<string>? cveIds) ||
                        !TryReadStrings(kbs, ref totalReferences, ref totalCharacters, token, out IReadOnlyList<string>? kbIds) ||
                        !TryReadStrings(superseded, ref totalReferences, ref totalCharacters, token, out IReadOnlyList<string>? rawSuperseded) ||
                        !TryNormalizeIds(rawSuperseded, out IReadOnlyList<string>? supersededIds))
                        return new(WindowsScanStatus.Partial, []);
                    items.Add(new(id, (int)((dynamic)identity).RevisionNumber, title,
                        (bool)((dynamic)update).IsInstalled, (bool)((dynamic)update).RebootRequired, cveIds, kbIds,
                        serverSelection, serviceId, supersededIds));
                }
                finally { Release(superseded); Release(kbs); Release(cves); Release(identity); Release(update); }
            }
            // Offline cache freshness and completeness are not established by a successful search.
            return new(WindowsScanStatus.Partial, items);
        }
        finally
        {
            if (started && job is not null)
            {
                try { ((dynamic)job).CleanUp(); }
                catch (COMException) { }
            }
            Release(updates); Release(result); Release(job); Release(searcher); Release(session);
            GC.KeepAlive(callback);
        }
    }

    private static bool TryReadStrings(object collection, ref int totalReferences, ref int totalCharacters, CancellationToken token, out IReadOnlyList<string> values)
    {
        int count = (int)((dynamic)collection).Count;
        if (count < 0 || count > MaximumReferences || (totalReferences += count) > MaximumTotalReferences) { values = []; return false; }
        string[]? items = new string[count];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (((dynamic)collection).Item(i) is not string { Length: > 0 and <= MaximumText } value || value.Any(char.IsControl) ||
                (totalCharacters += value.Length) > MaximumTotalCharacters)
            { values = []; return false; }
            items[i] = value;
        }
        values = items;
        return true;
    }

    internal static bool TryNormalizeIds(IReadOnlyList<string> values, out IReadOnlyList<string> normalized)
    {
        List<string> ids = new(values.Count);
        HashSet<Guid> unique = new();
        for (int i = 0; i < values.Count; i++)
        {
            if (!Guid.TryParse(values[i], out Guid id) || id == Guid.Empty) { normalized = []; return false; }
            if (unique.Add(id)) ids.Add(id.ToString("D"));
        }
        normalized = ids;
        return true;
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class SearchCallback
    {
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        [DispId(0)] public void Invoke(object job, object args) => Done.TrySetResult();
    }
}
