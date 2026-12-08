using System.Net;
using Vigiloom.Security.Application.Intelligence.SignatureBase;

namespace Vigiloom.Security.Application.Detection;

/// <summary>Matches attributed IOC source lines against structured host-event fields.</summary>
internal sealed class IocMatcher
{
    private readonly Dictionary<(string Kind, string Value), List<IocLine>> indicators = new();

    internal IocMatcher(byte[] hashes, byte[] addresses)
    {
        Add(IocSourceEligibility.HashPath, hashes);
        Add(IocSourceEligibility.C2Path, addresses);
    }

    private void Add(string path, byte[] content)
    {
        foreach (IocLine? line in IocParser.Parse(path, content))
        {
            if (line.Value is null || line.Kind == "unsupported") continue;
            (string Kind, string) key = (line.Kind, line.Value.ToLowerInvariant());
            if (!indicators.TryGetValue(key, out List<IocLine>? matches)) indicators.Add(key, matches = []);
            matches.Add(line);
        }
    }

    internal IEnumerable<IocMatch> Match(HostEvent hostEvent)
    {
        if (hostEvent.Status != HostEventStatus.Ready) yield break;
        foreach ((string field, List<string> values) in hostEvent.Fields)
        {
            foreach (string? value in values)
            {
                if (field is "DestinationIp" or "SourceIp")
                {
                    if (IPAddress.TryParse(value, out IPAddress? ip) && !value.Contains('%'))
                        foreach (IocMatch? match in Find("ip", ip.ToString(), field)) yield return match;
                }
                else if (field is "DestinationHostname" or "SourceHostname" or "QueryName")
                {
                    foreach (IocMatch? match in Find("domain", value, field)) yield return match;
                }
                else if (field == "Hashes")
                {
                    foreach (string? item in value.Split(','))
                    {
                        int separator = item.IndexOf('=');
                        if (separator < 1) continue;
                        string kind = item[..separator].Trim().ToLowerInvariant();
                        if (kind is not ("md5" or "sha1" or "sha256")) continue;
                        foreach (IocMatch? match in Find(kind, item[(separator + 1)..].Trim(), field)) yield return match;
                    }
                }
            }
        }
    }

    private IEnumerable<IocMatch> Find(string kind, string value, string field)
    {
        if (!indicators.TryGetValue((kind, value.ToLowerInvariant()), out List<IocLine>? lines)) yield break;
        foreach (IocLine? line in lines) yield return new(kind, line.Value!, field, line.Number);
    }
}

internal sealed record IocMatch(string Kind, string Value, string Field, int SourceLine);
