using System.Xml.Linq;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Esxi;

internal sealed record InventoryObject(string Type, string Id, Dictionary<string, XElement> Values, HashSet<string> Missing)
{
    public XElement? this[string key] => Values.GetValueOrDefault(key);
}

internal static class PropertyReader
{
    internal static async Task<List<InventoryObject>> InventoryAsync(this HostSession session, CancellationToken token)
    {
        XElement view = await session.SendAsync("CreateContainerView", token, session.Manager("viewManager"),
            session.Manager("rootFolder", "container"), new XElement(Vim + "type", "HostSystem"),
            new XElement(Vim + "type", "Datastore"), new XElement(Vim + "type", "VirtualMachine"),
            new XElement(Vim + "recursive", true));
        string id = view.Element(Vim + "returnval")?.Value ?? throw new HostException(HostFault.InvalidResponse);

        // A view is scoped to this short-lived session and is destroyed on logout.
        XElement filter = new(Vim + "specSet",
            Properties("HostSystem", "name", "summary.hardware", "summary.config.product", "summary.quickStats",
                "config.network.pnic", "config.network.vnic", "config.service.service", "vm"),
            Properties("Datastore", "summary", "info"),
            Properties("VirtualMachine", "name", "summary.config", "summary.quickStats", "runtime.powerState",
                "runtime.host", "guest.guestFullName", "config.hardware.device"),
            new XElement(Vim + "objectSet", Reference("obj", "ContainerView", id), new XElement(Vim + "skip", true),
                new XElement(Vim + "selectSet", new XAttribute(Xsi + "type", "TraversalSpec"),
                    new XElement(Vim + "type", "ContainerView"), new XElement(Vim + "path", "view"),
                    new XElement(Vim + "skip", false))));
        return await session.ReadAsync(filter, token);
    }

    internal static XElement Properties(string type, params string[] paths) =>
        new(Vim + "propSet", new XElement(Vim + "type", type), new XElement(Vim + "all", false),
            paths.Select(path => new XElement(Vim + "pathSet", path)));

    internal static async Task<List<InventoryObject>> ReadAsync(this HostSession session, XElement filter, CancellationToken token)
    {
        List<InventoryObject> objects = [];
        XElement response = await session.SendAsync("RetrievePropertiesEx", token, session.Manager("propertyCollector"),
            filter, new XElement(Vim + "options", new XElement(Vim + "maxObjects", 100)));
        while (response.Element(Vim + "returnval") is XElement page)
        {
            foreach (XElement row in page.Elements(Vim + "objects"))
            {
                XElement reference = row.Element(Vim + "obj") ?? throw new HostException(HostFault.InvalidResponse);
                Dictionary<string, XElement> values = [];
                foreach (XElement entry in row.Elements(Vim + "propSet"))
                    if (entry.Element(Vim + "name") is XElement name && entry.Element(Vim + "val") is XElement value)
                        values[name.Value] = value;
                HashSet<string> missing = row.Elements(Vim + "missingSet")
                    .Select(entry => entry.Element(Vim + "path")?.Value ?? "").ToHashSet(StringComparer.Ordinal);
                objects.Add(new((string?)reference.Attribute("type") ?? "", reference.Value, values, missing));
            }
            if (page.Element(Vim + "token")?.Value is not { Length: > 0 } continuation) return objects;
            response = await session.SendAsync("ContinueRetrievePropertiesEx", token, session.Manager("propertyCollector"),
                new XElement(Vim + "token", continuation));
        }
        throw new HostException(HostFault.InvalidResponse);
    }
}
