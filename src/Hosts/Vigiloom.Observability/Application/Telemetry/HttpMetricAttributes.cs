using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;

namespace Vigiloom.Observability.Application.Telemetry;

internal static class HttpMetricAttributes
{
    internal static KeyValue[] Order(IEnumerable<KeyValue> attributes)
    {
        KeyValue[] ordered = attributes.ToArray();
        Array.Sort(ordered, static (left, right) => string.CompareOrdinal(left.Key, right.Key));
        return ordered;
    }

    internal static string DimensionKeys(KeyValue[] ordered) =>
        string.Join("\0", ordered.Where(x => x.Key is not ("error.type" or "http.response.status_code" or
                "http.route" or "aspnetcore.request.is_unhandled" or "network.protocol.version"))
            .Select(x => Convert.ToBase64String(Encoding.UTF8.GetBytes(x.Key))));

    // KeyValueList frames each serialized attribute with its length. These keys are local to one query.
    internal static ByteString Values(KeyValue[] ordered, bool includeRoute, out bool hasRoute)
    {
        hasRoute = false;
        KeyValueList list = new();
        foreach (KeyValue item in ordered)
        {
            if (item.Key == "http.route")
            {
                hasRoute = true;
                if (!includeRoute) continue;
            }
            list.Values.Add(item);
        }
        return list.ToByteString();
    }
}
