using System.Net.Sockets;
using NetPace.Core;
using NetPace.Core.Clients.Ookla;
using NetPace.Core.Settings;
using Vigiloom.Contracts.SpeedTests;

namespace Vigiloom.Network.Application.SpeedTests;

public sealed record SpeedMeasurement(SpeedTestState State, string? Server = null, string? City = null, string? Country = null,
    double? DownloadMbps = null, double? UploadMbps = null, double? LatencyMilliseconds = null, long? Bytes = null,
    double? Latitude = null, double? Longitude = null, string? DiagnosticCode = null);

public interface ISpeedProbe
{
    Task<SpeedMeasurement> MeasureAsync(SpeedLease lease, CancellationToken token);
}

/// <summary>Uses NetPace for discovery and download, and continuous HTTP upload lanes.</summary>
public sealed class SpeedtestNetProbe : ISpeedProbe
{
    public const string HttpClientName = "SpeedtestNet";
    internal const int DefaultTargetMilliseconds = 15_000;
    internal const int DefaultParallelRequests = 4;
    private readonly ISpeedTestService? testService;
    private readonly Func<IServer, SpeedLease, Action<double?>, CancellationToken,
        Task<SpeedPhaseResult>>? testUpload;
    private readonly IHttpMessageHandlerFactory? handlerFactory;
    private readonly int targetMilliseconds;
    private readonly int parallelRequests;
    private readonly bool defaultMultiServer;

    private readonly ILogger<SpeedtestNetProbe>? logger;

    public SpeedtestNetProbe(IHttpMessageHandlerFactory handlerFactory, ILogger<SpeedtestNetProbe>? logger = null)
        : this(handlerFactory, DefaultTargetMilliseconds, DefaultParallelRequests, true) => this.logger = logger;
    internal SpeedtestNetProbe(IHttpMessageHandlerFactory handlerFactory, int targetMilliseconds, int parallelRequests, bool defaultMultiServer = false)
    {
        this.handlerFactory = handlerFactory;
        this.targetMilliseconds = targetMilliseconds;
        this.parallelRequests = parallelRequests;
        this.defaultMultiServer = defaultMultiServer;
    }
    internal SpeedtestNetProbe(ISpeedTestService testService, int targetMilliseconds,
        Func<IServer, SpeedLease, Action<double?>, CancellationToken,
            Task<SpeedPhaseResult>> testUpload)
    {
        this.testService = testService;
        this.testUpload = testUpload;
        this.targetMilliseconds = targetMilliseconds;
        parallelRequests = DefaultParallelRequests;
    }

    public Task<SpeedMeasurement> MeasureAsync(SpeedLease lease, CancellationToken token) =>
        MeasureAsync(lease, null, token, multiServerDownload: defaultMultiServer);

    public async Task<SpeedMeasurement> MeasureAsync(SpeedLease lease, int? serverId, CancellationToken token,
        bool multiServerDownload = false, IReadOnlyList<int>? fixedDownloadServerIds = null)
    {
        if (serverId is <= 0) throw new ArgumentOutOfRangeException(nameof(serverId));
        if (fixedDownloadServerIds is not null && (serverId is not null || !multiServerDownload ||
            fixedDownloadServerIds.Count is < 1 or > 4 || fixedDownloadServerIds.Any(id => id <= 0) ||
            fixedDownloadServerIds.Distinct().Count() != fixedDownloadServerIds.Count))
            throw new ArgumentException("Specify one to four distinct positive server IDs in multi-server mode.", nameof(fixedDownloadServerIds));
        if (token.IsCancellationRequested) return new(SpeedTestState.Cancelled, DiagnosticCode: "cancelled_before_start");
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(lease.TimeoutSeconds));
        SpeedTrafficBudget? budget = new((long)lease.MaxMiB * 1024 * 1024, () =>
        {
            try { deadline.Cancel(); }
            catch (ObjectDisposedException) { }
        }, deadline.Token);
        SpeedHttpTransport.EndpointGuard? guard = null;
        using HttpClient? transport = testService is null ? SpeedHttpTransport.CreateTransport(handlerFactory!, budget, out guard) : null;
        ISpeedTestService service = testService ?? CreateService(1, transport!, parallelRequests);
        IServer? selected = null;
        IServer[] downloadServers = [];
        double? latency = null, download = null, upload = null;
        long? bytes = null;
        try
        {
            IServer[]? candidates = fixedDownloadServerIds is null
                ? transport is null ? [] : await SpeedServerDiscovery.GetSuggestedServersAsync(transport, deadline.Token, serverId)
                : await ResolveFixedServersAsync(fixedDownloadServerIds);
            if (serverId is not null) candidates = candidates.Where(MatchesServer).ToArray();
            bool usedSuggestions = candidates.Length > 0;
            if (fixedDownloadServerIds is not null && candidates.Length != fixedDownloadServerIds.Count)
                return new(SpeedTestState.NoServer, Bytes: transport is null ? null : budget.BytesTransferred, DiagnosticCode: "fixed_server_not_found");
            if (candidates.Length == 0 && fixedDownloadServerIds is null)
                candidates = (await service.GetServersAsync(deadline.Token)).Where(SpeedServerDiscovery.IsValidCandidate).Where(MatchesServer)
                    .Take(serverId is null ? 20 : 1).ToArray();
            if (candidates.Length == 0) return new(SpeedTestState.NoServer, DiagnosticCode: serverId is null ? "no_valid_servers" : "server_not_found");
            guard?.Allow(candidates);
            if (multiServerDownload && serverId is null && transport is not null)
            {
                IServer[]? ranked = await SpeedServerDiscovery.RankServersAsync(service, candidates, deadline.Token);
                if (ranked.Length == 0 && usedSuggestions && !budget.Reached && fixedDownloadServerIds is null)
                {
                    candidates = (await service.GetServersAsync(deadline.Token)).Where(SpeedServerDiscovery.IsValidCandidate).Take(20).ToArray();
                    guard!.Allow(candidates);
                    ranked = await SpeedServerDiscovery.RankServersAsync(service, candidates, deadline.Token);
                }
                if (ranked.Length == 0)
                    return new(budget.Reached ? SpeedTestState.BudgetExceeded : SpeedTestState.NoServer,
                        Bytes: budget.BytesTransferred, DiagnosticCode: budget.Reached ? "traffic_budget" : "no_reachable_servers");
                if (fixedDownloadServerIds is not null && ranked.Length != fixedDownloadServerIds.Count)
                    return new(SpeedTestState.NoServer, Bytes: budget.BytesTransferred, DiagnosticCode: "fixed_server_unreachable");
                downloadServers = fixedDownloadServerIds is null ? ranked.Take(parallelRequests).ToArray()
                    : fixedDownloadServerIds.Select(id => ranked.Single(candidate => candidate is OoklaServer ookla && ookla.Id == id)).ToArray();
                selected = downloadServers[0];
            }
            else
            {
                LatencyTestResult fastest;
                try { fastest = await service.GetFastestServerByLatencyAsync(candidates, deadline.Token); }
                catch (Exception ex) when (ex.Message == "No servers available")
                {
                    if (!usedSuggestions || budget.Reached || serverId is not null)
                        return new(budget.Reached ? SpeedTestState.BudgetExceeded : SpeedTestState.NoServer,
                            Bytes: transport is null ? null : budget.BytesTransferred, DiagnosticCode: budget.Reached ? "traffic_budget" : "no_reachable_servers");
                    candidates = (await service.GetServersAsync(deadline.Token)).Where(SpeedServerDiscovery.IsValidCandidate).Take(20).ToArray();
                    if (candidates.Length == 0) return new(SpeedTestState.NoServer, Bytes: budget.BytesTransferred, DiagnosticCode: "no_reachable_servers");
                    guard!.Allow(candidates);
                    try { fastest = await service.GetFastestServerByLatencyAsync(candidates, deadline.Token); }
                    catch (Exception fallbackError) when (fallbackError.Message == "No servers available")
                    {
                        return new(budget.Reached ? SpeedTestState.BudgetExceeded : SpeedTestState.NoServer,
                            Bytes: budget.BytesTransferred, DiagnosticCode: budget.Reached ? "traffic_budget" : "no_reachable_servers");
                    }
                }
                selected = fastest.Server;
                downloadServers = [selected];
            }
            latency = (await service.GetServerLatencyAsync(selected, deadline.Token)).LatencyMilliseconds;
            SpeedPhaseResult down = await MeasureDownloadAsync(value => download = value);
            SpeedPhaseResult up = await MeasureUploadAsync(value => upload = value);
            bytes = down.Bytes + up.Bytes;
            deadline.Token.ThrowIfCancellationRequested();
            bool sufficientDuration = down.HasEnoughData(targetMilliseconds) && up.HasEnoughData(targetMilliseconds);
            SpeedTestState state = budget.Reached ? SpeedTestState.BudgetExceeded :
                download is not null && upload is not null && down.Failures == 0 && up.Failures == 0 &&
                !down.TimedOut && !up.TimedOut && sufficientDuration
                ? SpeedTestState.Success : download is not null || upload is not null ? SpeedTestState.Partial : SpeedTestState.Failed;
            if (state == SpeedTestState.Partial && sufficientDuration && (down.Failures > 0 || up.Failures > 0))
                logger?.LogWarning("Speed test {RunId} incomplete. Download: {DownMs} ms, {DownFailures} failures ({DownReason}). Upload: {UpMs} ms, {UpFailures} failures ({UpReason})",
                    lease.Id, down.Milliseconds, down.Failures, down.FirstFailure, up.Milliseconds, up.Failures, up.FirstFailure);
            return Result(state, state == SpeedTestState.Success ? null : down.TimedOut || up.TimedOut ? "phase_timeout" : sufficientDuration ? "measurement_incomplete" : "short_sample");
        }

        catch (OperationCanceledException)
        {
            return Result(token.IsCancellationRequested ? SpeedTestState.Cancelled : budget.Reached ? SpeedTestState.BudgetExceeded : SpeedTestState.TimedOut,
                token.IsCancellationRequested ? "cancelled" : budget.Reached ? "traffic_budget" : "timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Xml.XmlException or FormatException or InvalidOperationException or ArgumentException)
        {
            return Result(budget.Reached ? SpeedTestState.BudgetExceeded : download is not null || upload is not null ? SpeedTestState.Partial : SpeedTestState.Failed,
                budget.Reached ? "traffic_budget" : "provider_error");
        }

        bool MatchesServer(IServer candidate) => serverId is null || candidate is OoklaServer server && server.Id == serverId;

        async Task<IServer[]> ResolveFixedServersAsync(IReadOnlyList<int> ids)
        {
            Dictionary<int, IServer> found = new();
            if (transport is not null)
            {
                IServer[][] responses = await Task.WhenAll(ids.Select(id => SpeedServerDiscovery.GetSuggestedServersAsync(transport, deadline.Token, id)));
                foreach (OoklaServer? candidate in responses.SelectMany(response => response).OfType<OoklaServer>())
                    if (ids.Contains(candidate.Id)) found.TryAdd(candidate.Id, candidate);
            }
            if (found.Count != ids.Count)
            {
                IServer[] directory = await service.GetServersAsync(deadline.Token);
                foreach (OoklaServer? candidate in directory.OfType<OoklaServer>().Where(SpeedServerDiscovery.IsValidCandidate))
                    if (ids.Contains(candidate.Id)) found.TryAdd(candidate.Id, candidate);
            }
            return ids.Where(found.ContainsKey).Select(id => found[id]).ToArray();
        }

        Task<SpeedPhaseResult> MeasureUploadAsync(Action<double?> update) =>
            testUpload is not null
                ? testUpload(selected!, lease, update, deadline.Token)
                : ContinuousSpeedUpload.RunAsync(transport!, selected!, budget, lease.MaxMiB,
                    targetMilliseconds, PhaseDeadlineSeconds(lease.TimeoutSeconds),
                    multiServerDownload && serverId is null ? 6 : parallelRequests,
                    update, deadline.Token);

        async Task<SpeedPhaseResult> MeasureDownloadAsync(Action<double?> update)
        {
            long total = 0, milliseconds = 0;
            List<(long Bytes, long Milliseconds)> rateSamples = new();
            int failures = 0;
            string? firstFailure = null;
            bool timedOut = false, downloadStable = false, retried = false;
            int batchMiB = 1;
            int maximumDownloadSize = 4000;
            int downloadConcurrency = parallelRequests;
            System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using CancellationTokenSource phaseDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            phaseDeadline.CancelAfter(TimeSpan.FromSeconds(PhaseDeadlineSeconds(lease.TimeoutSeconds)));
            long phaseLimit = Math.Max(1, lease.MaxMiB / 2) * 1024L * 1024L;
            SpeedStability stability = new();
            long initialBytes = budget.BytesReceived;
            long windowStart = 0;
            Task? tick = null;
            for (int round = 0; round < 256 && milliseconds < targetMilliseconds && total < phaseLimit; round++)
            {
                int downloadSize = DownloadSize(batchMiB, maximumDownloadSize);
                long before = budget.BytesReceived;
                System.Diagnostics.Stopwatch batchClock = System.Diagnostics.Stopwatch.StartNew();
                SpeedHttpTransport.DownloadBatchResponses? responses = guard?.TrackDownloadBatch();
                SpeedTestResult sample;
                try
                {
                    Task<SpeedTestResult> batch = multiServerDownload && serverId is null && transport is not null
                        ? MeasureMultipleAsync()
                        : (testService ?? CreateService(batchMiB, transport!, downloadConcurrency, maximumDownloadSize))
                            .GetDownloadSpeedAsync(selected!, null, responses, phaseDeadline.Token, CancellationToken.None);
                    // Observe actual traffic independently of batch size. Finish the current
                    // batch normally so all of its bytes and failures contribute to the result.
                    while (!batch.IsCompleted && !phaseDeadline.IsCancellationRequested)
                    {
                        tick ??= Task.Delay(SpeedStability.IntervalMilliseconds, phaseDeadline.Token);
                        if (await Task.WhenAny(batch, tick) == batch) break;
                        tick = null;
                        downloadStable = stability.Record(stopwatch.ElapsedMilliseconds - windowStart, budget.BytesReceived - initialBytes);
                    }
                    sample = await batch;

                    async Task<SpeedTestResult> MeasureMultipleAsync()
                    {
                        // Distribute a shared connection limit across all servers and measure the
                        // combined transfer over one common wall-clock interval.
                        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                        int perServerMiB = Math.Max(1, batchMiB / downloadServers.Length);
                        long targetBytes = Math.Min((long)batchMiB * 1024 * 1024, Math.Max(0, phaseLimit - total));
                        using CancellationTokenSource batchDeadline = CancellationTokenSource.CreateLinkedTokenSource(phaseDeadline.Token);
                        IEnumerable<Task<(long Bytes, int Succeeded, int Failed)>> tasks = downloadServers.Select(async (server, index) =>
                        {
                            int perServerConnections = downloadConcurrency / downloadServers.Length +
                                (index < downloadConcurrency % downloadServers.Length ? 1 : 0);
                            ISpeedTestService worker = CreateService(perServerMiB, transport!, perServerConnections, maximumDownloadSize, downloadSize);
                            long bytesProcessed = 0;
                            int succeeded = 0;
                            int failed = 0;
                            for (int subBatch = 1; subBatch <= 256 && !batchDeadline.IsCancellationRequested; subBatch++)
                            {
                                SpeedTestResult part;
                                try
                                {
                                    part = await worker.GetDownloadSpeedAsync(server, null, responses, phaseDeadline.Token, batchDeadline.Token);
                                }
                                catch (OperationCanceledException) when (batchDeadline.IsCancellationRequested && !phaseDeadline.IsCancellationRequested)
                                {
                                    break;
                                }
                                bytesProcessed += Math.Max(0, part.BytesProcessed);
                                succeeded += part.RequestsSucceeded;
                                failed += part.RequestsFailed;
                                if (budget.BytesReceived - before >= targetBytes)
                                {
                                    batchDeadline.Cancel();
                                    break;
                                }
                                if (part.RequestsFailed > 0) break;
                                if (part.RequestsSucceeded == 0)
                                {
                                    if (!batchDeadline.IsCancellationRequested) failed++;
                                    break;
                                }
                            }
                            return (Bytes: bytesProcessed, Succeeded: succeeded, Failed: failed);
                        });
                        (long Bytes, int Succeeded, int Failed)[] results = await Task.WhenAll(tasks);
                        return new SpeedTestResult { BytesProcessed = results.Sum(result => result.Bytes),
                            ElapsedMilliseconds = clock.ElapsedMilliseconds,
                            RequestsSucceeded = results.Sum(result => result.Succeeded),
                            RequestsFailed = results.Sum(result => result.Failed),
                            Latency = null };
                    }
                }
                catch (OperationCanceledException) when (phaseDeadline.IsCancellationRequested && !deadline.IsCancellationRequested)
                {
                    if (transport is not null)
                    {
                        long partialBytes = Math.Max(0, budget.BytesReceived - before);
                        total += partialBytes;
                        if (partialBytes > 0)
                        {
                            milliseconds = stopwatch.ElapsedMilliseconds;
                            if (batchClock.ElapsedMilliseconds > 0)
                                rateSamples.Add((partialBytes, batchClock.ElapsedMilliseconds));
                            if (rateSamples.Count > 0) update(SpeedMeasurementMath.CalculateTrimmedRate(rateSamples));
                        }
                    }
                    failures++;
                    timedOut = true;
                    break;
                }
                finally
                {
                    if (responses is not null) guard!.StopTrackingDownloadBatch(responses);
                }
                long transferred = transport is null ? sample.BytesProcessed : budget.BytesReceived - before;
                total += Math.Max(0, transferred);
                if (!retried && total < phaseLimit && responses?.OnlyIoFailures(sample.RequestsFailed) == true)
                {
                    // Discard one interrupted batch, but charge all its traffic. Require fresh
                    // stability evidence from the retry, even if the previous window was steady.
                    retried = true;
                    downloadConcurrency = Math.Max(downloadServers.Length, downloadConcurrency / 2);
                    downloadStable = false;
                    tick = null;
                    stability = new();
                    windowStart = stopwatch.ElapsedMilliseconds;
                    initialBytes = budget.BytesReceived;
                    continue;
                }
                if (downloadSize > 1000 && sample.RequestsSucceeded == 0 &&
                    responses?.OnlyMissingFiles(sample.RequestsFailed) == true)
                {
                    // Only explicit 404/410 responses prove this particular asset is absent.
                    // Remember the smaller ceiling so a later batch cannot retry the missing size.
                    maximumDownloadSize = SmallerDownloadSize(downloadSize);
                    continue;
                }
                milliseconds += Math.Max(0, sample.ElapsedMilliseconds);
                failures += sample.RequestsFailed;
                if (sample.RequestsFailed > 0) firstFailure ??= responses?.FirstFailure ?? "unspecified";
                if (sample.RequestsSucceeded == 0 || sample.ElapsedMilliseconds < 0 || transferred <= 0)
                {
                    if (sample.RequestsFailed == 0) failures++;
                    firstFailure ??= "no usable transfer";
                    if (rateSamples.Count > 0) update(SpeedMeasurementMath.CalculateTrimmedRate(rateSamples));
                    break;
                }
                if (sample.ElapsedMilliseconds == 0)
                {
                    // Count the traffic, but omit an unmeasurably short batch from the rate.
                    // Try a larger batch while a whole MiB of the phase budget remains.
                    long remainingMiB = (phaseLimit - total) / (1024 * 1024);
                    if (remainingMiB < 1) break;
                    batchMiB = (int)Math.Min(batchMiB * 4L, remainingMiB);
                    continue;
                }
                rateSamples.Add((transferred, sample.ElapsedMilliseconds));
                update(SpeedMeasurementMath.CalculateTrimmedRate(rateSamples));
                if (downloadStable) break;
                if (!retried && multiServerDownload && serverId is null && transport is not null && milliseconds < targetMilliseconds / 2)
                    downloadConcurrency = SpeedMeasurementMath.NextDownloadConcurrency(downloadConcurrency, downloadServers.Length, transferred, sample.ElapsedMilliseconds);
                batchMiB = SpeedMeasurementMath.NextBatchMiB(batchMiB, transferred, sample.ElapsedMilliseconds, milliseconds, phaseLimit - total, targetMilliseconds);
            }
            return new(total, milliseconds, failures, timedOut, downloadStable, firstFailure);
        }

        SpeedMeasurement Result(SpeedTestState state, string? diagnostic)
        {
            OoklaServer? server = selected as OoklaServer;
            string? display = selected is null ? null : server is { Id: > 0 }
                ? $"{server.Sponsor} (#{server.Id}) · {new Uri(selected.Url).Host}"
                : new Uri(selected.Url).Host;
            if (display is { Length: > 253 }) display = display[..253];
            bool validCoordinates = server is not null && double.IsFinite(server.Latitude) && double.IsFinite(server.Longitude) &&
                server.Latitude is >= -90 and <= 90 && server.Longitude is >= -180 and <= 180;
            return new(state, display, selected?.Location, server?.Country,
                download, upload, latency, transport is not null ? budget.BytesTransferred : bytes,
                validCoordinates ? server!.Latitude : null, validCoordinates ? server!.Longitude : null, diagnostic);
        }
    }

    internal static double PhaseDeadlineSeconds(int timeoutSeconds) => Math.Max(3, timeoutSeconds / 2d - 2);

    private static int DownloadSize(int batchMiB, int maximum) => Math.Min(maximum,
        batchMiB switch { >= 64 => 4000, >= 16 => 3000, >= 8 => 2000, >= 4 => 1500, _ => 1000 });

    private static int SmallerDownloadSize(int size) => size switch
    {
        4000 => 3000, 3000 => 2000, 2000 => 1500, _ => 1000
    };

    private static ISpeedTestService CreateService(int batchMiB, HttpClient transport, int parallelRequests, int maximumDownloadSize = 4000, int? forcedDownloadSize = null)
    {
        int downloadSize = forcedDownloadSize ?? DownloadSize(batchMiB, maximumDownloadSize);
        OoklaSpeedtestSettings settings = new(Profile.Medium)
        {
            ServersUrl = "https://c.speedtest.net/speedtest-servers-static.php",
            LatencyTest = new LatencyTestSettings { LatencyTestIterations = 3, LatencyTestIntervalMilliseconds = 50, LoadedLatencyEnabled = false },
            DownloadTest = new DownloadTestSettings { DownloadSizeMb = batchMiB, DownloadParallelTasks = parallelRequests },
            DownloadSizes = [downloadSize],
            DownloadSizeIterations = Math.Clamp(batchMiB, 8, 128)
        };
        return new OoklaSpeedtest(settings, transport);
    }

    public static SocketsHttpHandler CreatePrimaryHandler() => SpeedHttpTransport.CreatePrimaryHandler();
}
