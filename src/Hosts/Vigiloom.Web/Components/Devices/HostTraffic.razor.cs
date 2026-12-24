using Microsoft.AspNetCore.Components;
using Vigiloom.Contracts.Agent;
using Vigiloom.Web.Client.Components;
using static Vigiloom.Web.Components.Layout.ConsoleText;

namespace Vigiloom.Web.Components.Devices;

public partial class HostTraffic
{
    [Inject] private IHostMonitoringClient Host { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private ILogger<HostTraffic> Logger { get; set; } = default!;
    [CascadingParameter] private HttpContext HttpContext { get; set; } = default!;
    [Parameter, EditorRequired] public DeviceDetails Device { get; set; } = default!;
    [Parameter] public HostMetricValue[] Snapshot { get; set; } = [];
    [Parameter] public DateTimeOffset Until { get; set; }
    [Parameter] public int Minutes { get; set; }
    [Parameter] public string RangeLabel { get; set; } = "";

    private static string Title => T("網路流量", "网络流量", "Network traffic");
    private static string Receive => T("接收", "接收", "Receive");
    private static string Send => T("傳送", "发送", "Send");
    private static string Unavailable => T("無法取得完整流量趨勢", "无法获取完整流量趋势", "Full traffic trend unavailable");
    private NetworkAdapterInfo[] choices = [];
    private NetworkAdapterInfo? selected;
    private DateTimeOffset? snapshotTime;
    private Direction rx, tx;
    private TimeSeriesPoint[] points = [];
    private bool loading;
    private bool incomplete;
    private double scale;
    private string unit = "";

    private int BucketMinutes => Minutes >= 720 ? 5 : 1;
    private string BucketLabel => BucketMinutes == 1 ? T("每分鐘平均", "每分钟平均", "1-minute averages")
        : T("每 5 分鐘平均", "每 5 分钟平均", "5-minute averages");
    private string AdapterLink(string id) => new UriBuilder(Navigation.GetUriWithQueryParameter("adapter", id)) { Fragment = "traffic-heading" }.Uri.AbsoluteUri;
    private static string Reading(double? value) => value is > 0 and < 0.01 ? "< 0.01" : Number(value);
    private string Rate(double? bytes) => Reading(bytes * scale);

    protected override async Task OnParametersSetAsync()
    {
        points = [];
        snapshotTime = null;
        incomplete = false;
        HashSet<string> observed = Snapshot.Select(item => item.Dimension).OfType<string>().ToHashSet(StringComparer.Ordinal);
        HashSet<string> followed = new(Device.Follow?.AdapterIds ?? [], StringComparer.Ordinal);
        choices = Device.Adapters.Length > 0
            ? Device.Adapters.OrderByDescending(item => item.Addresses.Contains(Device.Address))
                .ThenByDescending(item => followed.Contains(item.Id))
                .ThenByDescending(item => item.PingAddresses(true).Any())
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray()
            : observed.Order(StringComparer.Ordinal).Select(id => new NetworkAdapterInfo(id, id, null, [])).ToArray();
        string? requested = HttpContext.Request.Query["adapter"];
        selected = choices.FirstOrDefault(item => item.Id == requested)
            ?? choices.FirstOrDefault(item => observed.Contains(item.Id))
            ?? choices.FirstOrDefault();
        loading = selected is not null && Snapshot.Length > 0;
        if (selected is null || !loading) return;

        string adapterId = selected.Id;
        Guid agentId = Snapshot[0].AgentId;
        HostMetricValue[] current = Snapshot.Where(item => item.Dimension == adapterId && item.AgentId == agentId).ToArray();
        int seconds = BucketMinutes * 60;
        DateTimeOffset from = Until.AddMinutes(-Minutes);
        CancellationToken token = HttpContext.RequestAborted;
        Task<HostMetricAggregate?> receive = ReadAsync(AgentMetricKind.NetworkReceivedBytesPerSecond);
        Task<HostMetricAggregate?> send = ReadAsync(AgentMetricKind.NetworkSentBytesPerSecond);
        await Task.WhenAll(receive, send);
        loading = false;
        HostMetricAggregate? received = await receive;
        HostMetricAggregate? sent = await send;
        incomplete = received is null or { HasIncompleteBuckets: true } || sent is null or { HasIncompleteBuckets: true };
        snapshotTime = current.FirstOrDefault()?.OccurredAt;
        rx = new(Latest(AgentMetricKind.NetworkReceivedBytesPerSecond), Latest(AgentMetricKind.NetworkReceivedErrorsPerSecond), received);
        tx = new(Latest(AgentMetricKind.NetworkSentBytesPerSecond), Latest(AgentMetricKind.NetworkSentErrorsPerSecond), sent);
        double peak = Math.Max(Math.Max(rx.Peak ?? 0, tx.Peak ?? 0), Math.Max(rx.Latest ?? 0, tx.Latest ?? 0));
        (scale, unit) = (peak * 8) switch
        {
            >= 1e9 => (8 / 1e9, "Gbps"),
            >= 1e6 => (8 / 1e6, "Mbps"),
            >= 1e3 => (8 / 1e3, "Kbps"),
            _ => (8d, "bps")
        };
        if (rx.Values.Count + tx.Values.Count == 0) return;
        long start = from.ToUnixTimeSeconds() / seconds * seconds;
        long end = Until.AddTicks(-1).ToUnixTimeSeconds();
        points = Enumerable.Range(0, (int)((end - start) / seconds + 1))
            .Select(index => DateTimeOffset.FromUnixTimeSeconds(start + index * seconds))
            .Select(at => new TimeSeriesPoint(at, ScalePoint(rx, at), ScalePoint(tx, at))).ToArray();

        double? ScalePoint(Direction direction, DateTimeOffset at) => direction.Values.TryGetValue(at, out double value) ? Math.Round(value * scale, 4) : null;
        double? Latest(AgentMetricKind kind) => current.FirstOrDefault(item => item.Kind == kind)?.Value;

        async Task<HostMetricAggregate?> ReadAsync(AgentMetricKind kind)
        {
            try { return await Host.AggregateMetricsAsync(Device.Id, agentId, from, Until, kind, "system.network", adapterId, seconds, token); }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is HttpRequestException or OperationCanceledException or UnauthorizedAccessException or ArgumentException)
            {
                Logger.LogWarning(exception, "Could not read {Kind} for device {DeviceId}.", kind, Device.Id);
                return null;
            }
        }
    }

    private readonly record struct Direction(double? Latest, double? Errors, HostMetricAggregate? History)
    {
        public double? Peak => History?.Buckets.Max(bucket => (double?)bucket.Maximum);
        public double? Average => History?.Buckets.Sum(bucket => bucket.Samples) is > 0 and long count
            ? History.Buckets.Sum(bucket => bucket.Average * bucket.Samples) / count : null;
        public Dictionary<DateTimeOffset, double> Values { get; } =
            History?.Buckets.ToDictionary(bucket => bucket.Start, bucket => bucket.Average) ?? [];
    }
}
