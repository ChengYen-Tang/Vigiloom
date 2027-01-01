using System.Buffers.Binary;
using System.Net;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security.Application.Inventory;

internal static class RuntimeOrdering
{
    // Stable ties retain the snapshot's chunk and item order. Unknown values always come last.
    public static IEnumerable<RuntimeRow> Sort(List<RuntimeRow> rows, string sort)
    {
        bool descending = sort.StartsWith('-');
        return (descending ? sort[1..] : sort) switch
        {
            "name" => Text(row => row.Name),
            "pid" => Number(row => row.Pid),
            "account" => Text(row => row.AccountName ?? row.RunAs),
            "cpu" => Number(row => row.Usage?.CpuPercent),
            "memory" => Number(row => row.Usage?.WorkingSetBytes),
            "started" => Number(row => row.StartedAt),
            "state" => Text(row => row.State),
            "startup" => Text(row => row.Startup),
            "port" => Number(row => row.Port),
            "protocol" => Text(row => row.Protocol),
            "address" => Number(row => AddressKey(row.Address)),
            _ => throw new ArgumentException("Unknown runtime sort field.", nameof(sort))
        };

        IOrderedEnumerable<RuntimeRow> Text(Func<RuntimeRow, string?> key) =>
            Order(key, StringComparer.OrdinalIgnoreCase, string.IsNullOrEmpty);

        IOrderedEnumerable<RuntimeRow> Number<T>(Func<RuntimeRow, T?> key) where T : struct =>
            Order(key, Comparer<T?>.Default, value => !value.HasValue);

        IOrderedEnumerable<RuntimeRow> Order<T>(Func<RuntimeRow, T> key, IComparer<T> comparer, Func<T, bool> missing) =>
            rows.OrderBy(key, Comparer<T>.Create((left, right) =>
            {
                int absent = missing(left).CompareTo(missing(right));
                return absent != 0 ? absent : descending ? comparer.Compare(right, left) : comparer.Compare(left, right);
            }));
    }

    private static UInt128? AddressKey(string? address)
    {
        if (!IPAddress.TryParse(address, out IPAddress? ip)) return null;
        Span<byte> bytes = stackalloc byte[16];
        ip.MapToIPv6().TryWriteBytes(bytes, out _);
        return BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }
}
