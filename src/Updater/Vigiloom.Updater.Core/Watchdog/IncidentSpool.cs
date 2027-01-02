using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.Updater.Core.Watchdog;

/// <summary>Single monitor writer, independent delivery reader. Published records are immutable.</summary>
public sealed class IncidentSpool(string stateDirectory, Guid deviceId, Guid agentId)
{
    private const int MaxAutomaticPackages = 3;
    private readonly string path = Path.Combine(stateDirectory, "incidents.json");
    private readonly DiagnosticFiles files = new(stateDirectory);
    private readonly Queue<ServiceSample> recent = new();
    private volatile State? state;

    private sealed record Item(DiagnosticIncident Incident, byte[]? Package, bool Delivered = false);
    private sealed record State(Guid DeviceId, Guid AgentId, string? Active, Item[] Items);

    public DiagnosticIncident[] Pending => state?.Items.Where(i => !i.Delivered).Select(i => i.Incident).ToArray() ?? [];

    public byte[]? Package(Guid id) => state?.Items.FirstOrDefault(i => i.Incident.Id == id && i.Incident.Ready)?.Package;

    public static ServiceSample Sample(Observation observation) => new(observation.At, observation.Condition,
        observation.Service.ProcessId, observation.Service.ExitCode, observation.Service.OperatingSystemRecovers,
        observation.Attempts, observation.Paused, observation.RestartRequested, observation.Pulse);

    public async Task ObserveAsync(Observation observation, CancellationToken token, Guid? collect = null,
        IReadOnlyList<DiagnosticIncident>? acknowledged = null)
    {
        State previous = state ?? await LoadAsync(token);
        DateTimeOffset now = observation.At;
        recent.Enqueue(Sample(observation));
        while (recent.Count > DiagnosticLimits.MaxSamples || recent.Peek().At < now.AddMinutes(-5)) recent.Dequeue();

        List<Item> items = [.. previous.Items.Where(i => now - i.Incident.FirstAt < TimeSpan.FromDays(DiagnosticLimits.RetentionDays))];
        bool changed = items.Count != previous.Items.Length;
        for (int i = 0; i < items.Count; ++i)
        {
            Item item = items[i];
            DiagnosticIncident incident = item.Incident;
            if (!item.Delivered && acknowledged?.Contains(incident) == true && incident.Ready)
            {
                items[i] = new(incident, null, true);
                changed = true;
            }
            else if (!incident.Ready && now >= incident.FirstAt.AddMinutes(1))
            {
                DiagnosticSnapshot snapshot = Unpack(item.Package!);
                DateTimeOffset until = incident.FirstAt.AddMinutes(1);
                JournalEvent[] after = await files.EventsAsync(incident.FirstAt.AddTicks(1), until, token);
                items[i] = new(incident with { Ready = true }, Pack(snapshot with
                {
                    Services = [.. snapshot.Services, .. recent.Where(s => s.At > incident.FirstAt && s.At <= until)
                        .Take(DiagnosticLimits.MaxSamples - snapshot.Services.Length)],
                    Events = [.. snapshot.Events, .. after]
                }));
                changed = true;
            }
        }

        string? active = previous.Active;
        if (observation.Condition is AgentCondition.Failed or AgentCondition.HeartbeatStalled or
            AgentCondition.Unresponsive or AgentCondition.GatewayUnavailable)
        {
            string fingerprint = Fingerprint(observation);
            int index = items.FindIndex(i => !i.Incident.Manual && i.Incident.Fingerprint == fingerprint);
            if (index < 0)
            {
                bool capture = items.Count(i => !i.Incident.Manual && i.Package is not null) < MaxAutomaticPackages;
                items.Add(await CaptureAsync(Guid.CreateVersion7(), observation, fingerprint, false, capture, token));
                changed = true;
            }
            else if (active != fingerprint)
            {
                Item item = items[index];
                items[index] = new(item.Incident with { Occurrences = item.Incident.Occurrences + 1, LastAt = now }, item.Package);
                changed = true;
            }
            // A failure observed after a restart is another occurrence. Polls during backoff are not.
            active = observation.RestartRequested ? null : fingerprint;
        }
        else if (observation.Condition is AgentCondition.Running or AgentCondition.Stopped)
            active = null;

        if (collect is Guid request && request.Version == 7 && items.All(i => i.Incident.Id != request)
            && !items.Any(i => i.Incident.Manual && i.Package is not null))
        {
            items.Add(await CaptureAsync(request, observation, Fingerprint(observation), true, true, token));
            changed = true;
        }
        if (!changed && active == previous.Active) return;
        while (items.Count > DiagnosticLimits.MaxIncidents)
        {
            int evict = items.FindIndex(i => i.Delivered);
            items.RemoveAt(evict < 0 ? items.FindIndex(i => i.Package is null) : evict);
        }
        await SaveAsync(new(deviceId, agentId, active, [.. items]), token);
    }

    private async Task<Item> CaptureAsync(Guid id, Observation observation, string fingerprint, bool manual,
        bool capture, CancellationToken token)
    {
        DateTimeOffset at = observation.At;
        DiagnosticIncident incident = new(id, at, at, observation.Condition, fingerprint, 1, manual, !capture);
        if (!capture) return new(incident, null);
        JournalEvent[] events = await files.EventsAsync(at.AddMinutes(-5), at, token);
        return new(incident, Pack(new(id, at, [.. recent.TakeLast(40)], events)));
    }

    private static string Fingerprint(Observation observation)
    {
        string signature = FormattableString.Invariant(
            $"{observation.Pulse?.Version}|{observation.Condition}|{observation.Service.ExitCode}|{observation.Pulse?.HeartbeatResult}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)));
    }

    private static byte[] Pack(DiagnosticSnapshot snapshot)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, true))
            JsonSerializer.Serialize(gzip, snapshot);
        if (output.Length > DiagnosticLimits.PackageBytes) throw new InvalidDataException("Diagnostic package too large.");
        return output.ToArray();
    }

    internal static DiagnosticSnapshot Unpack(byte[] bytes)
    {
        using MemoryStream input = new(bytes);
        using GZipStream gzip = new(input, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<DiagnosticSnapshot>(gzip) ?? throw new InvalidDataException();
    }

    private async Task<State> LoadAsync(CancellationToken token)
    {
        State empty = new(deviceId, agentId, null, []);
        try
        {
            if (new FileInfo(path).Length > 28_000_000) throw new InvalidDataException();
            State? loaded = JsonSerializer.Deserialize<State>(await File.ReadAllBytesAsync(path, token));
            if (loaded is not null && loaded.DeviceId == deviceId && loaded.AgentId == agentId)
                return state = loaded;
            await SaveAsync(empty, token);
        }
        catch (FileNotFoundException) { }
        return state = empty;
    }

    private async Task SaveAsync(State next, CancellationToken token)
    {
        await using (FileStream stream = new(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None,
            16 * 1024, FileOptions.Asynchronous))
            await JsonSerializer.SerializeAsync(stream, next, cancellationToken: token);
        File.Move(path + ".tmp", path, true);
        state = next;
    }
}
