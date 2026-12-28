using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Esxi;

internal sealed class NetworkCounters(IMemoryCache cache)
{
    internal sealed record Counters(int Receive, int Send, int Interval);

    internal async Task<HostSnapshot> CollectAsync(HostSession session, EsxiTarget target, List<InventoryObject> objects,
        HostSnapshot snapshot, CancellationToken token)
    {
        InventoryObject host = objects.Single(row => row.Type == "HostSystem");
        string key = $"esxi.net:{target.DeviceId:D}:{target.Address}";
        if (!cache.TryGetValue(key, out Counters? counters) || counters is null)
        {
            counters = await DiscoverAsync(session, host, token);
            cache.Set(key, counters, TimeSpan.FromHours(1));
        }

        Dictionary<string, Guid> guests = [];
        if (snapshot.Machines is { Length: > 0 })
        {
            HashSet<Guid> running = snapshot.Machines.Where(vm => vm.Power == VmPower.Running).Select(vm => vm.Id).ToHashSet();
            foreach (InventoryObject row in objects)
                if (row.Type == "VirtualMachine" && Mapping.GuestId(row) is Guid id && running.Contains(id))
                    guests[row.Id] = id;
        }

        List<EsxiTraffic> traffic = [];
        Dictionary<Guid, EsxiTraffic> rates = [];
        IEnumerable<XElement> specs = guests.Keys.Select(vm => Spec("VirtualMachine", vm, "", counters))
            .Prepend(Spec("HostSystem", host.Id, "*", counters));
        foreach (XElement[] batch in specs.Chunk(64))
        {
            XElement response = await session.SendAsync("QueryPerf", token,
                [session.Manager("perfManager"), .. batch]);
            foreach (XElement entity in response.Elements(Vim + "returnval"))
            {
                XElement? reference = entity.Element(Vim + "entity");
                if (reference?.Value == host.Id)
                    traffic.AddRange(Parse(entity, counters).Where(item => item.Adapter.Length > 0));
                else if (reference is not null && guests.TryGetValue(reference.Value, out Guid id))
                {
                    EsxiTraffic? aggregate = Parse(entity, counters).FirstOrDefault(item => item.Adapter.Length == 0);
                    if (aggregate is not null) rates[id] = aggregate;
                }
            }
        }
        VirtualMachine[]? machines = snapshot.Machines?.Select(vm => rates.TryGetValue(vm.Id, out EsxiTraffic? rate)
            ? vm with { ReceiveBytesPerSecond = rate.ReceivedBytesPerSecond, SendBytesPerSecond = rate.SentBytesPerSecond }
            : vm).ToArray();
        return snapshot with { Sample = snapshot.Sample with { Traffic = traffic.ToArray() }, Machines = machines };
    }

    private static async Task<Counters> DiscoverAsync(HostSession session, InventoryObject host, CancellationToken token)
    {
        XElement filter = new(Vim + "specSet", PropertyReader.Properties("PerformanceManager", "perfCounter"),
            new XElement(Vim + "objectSet", session.Manager("perfManager", "obj")));
        List<InventoryObject> results = await session.ReadAsync(filter, token);
        XElement? descriptors = results.FirstOrDefault()?["perfCounter"];
        int? receive = null, send = null;
        foreach (XElement counter in descriptors?.Elements() ?? [])
        {
            if (counter.Element(Vim + "groupInfo")?.Element(Vim + "key")?.Value != "net" ||
                counter.Element(Vim + "rollupType")?.Value != "average" ||
                counter.Element(Vim + "unitInfo")?.Element(Vim + "key")?.Value != "kiloBytesPerSecond" ||
                !int.TryParse(counter.Element(Vim + "key")?.Value, out int id)) continue;
            switch (counter.Element(Vim + "nameInfo")?.Element(Vim + "key")?.Value)
            {
                case "received": receive = id; break;
                case "transmitted": send = id; break;
            }
        }
        if (receive is null || send is null) throw new HostException(HostFault.Unavailable);
        XElement summary = await session.SendAsync("QueryPerfProviderSummary", token,
            session.Manager("perfManager"), Reference("entity", host.Type, host.Id));
        if (!int.TryParse(summary.Element(Vim + "returnval")?.Element(Vim + "refreshRate")?.Value, out int interval) || interval <= 0)
            throw new HostException(HostFault.Unavailable);
        return new(receive.Value, send.Value, interval);
    }

    private static XElement Spec(string type, string id, string instance, Counters counters)
    {
        XElement Metric(int key) => new(Vim + "metricId", new XElement(Vim + "counterId", key), new XElement(Vim + "instance", instance));
        return new(Vim + "querySpec", Reference("entity", type, id), new XElement(Vim + "maxSample", 1),
            Metric(counters.Receive), Metric(counters.Send), new XElement(Vim + "intervalId", counters.Interval));
    }

    internal static IEnumerable<EsxiTraffic> Parse(XElement entity, Counters counters)
    {
        Dictionary<string, EsxiTraffic> result = [];
        foreach (XElement series in entity.Elements(Vim + "value"))
        {
            XElement? metric = series.Element(Vim + "id");
            if (!int.TryParse(metric?.Element(Vim + "counterId")?.Value, out int key) ||
                key != counters.Receive && key != counters.Send ||
                !long.TryParse(series.Elements(Vim + "value").LastOrDefault()?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long kb)) continue;
            string instance = metric?.Element(Vim + "instance")?.Value ?? "";
            EsxiTraffic row = result.GetValueOrDefault(instance) ?? new(instance, null, null);
            result[instance] = key == counters.Receive ? row with { ReceivedBytesPerSecond = kb * 1024d }
                : row with { SentBytesPerSecond = kb * 1024d };
        }
        return result.Values;
    }
}
