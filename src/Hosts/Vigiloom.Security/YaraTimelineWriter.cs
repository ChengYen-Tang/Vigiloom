using System.Text.Json;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security;

internal sealed class YaraTimelineWriter(EventOutbox writer) : IYaraTimelineWriter
{
    public async Task RecordAsync(SecurityAnalysisDbContext db, Guid scanId, Guid deviceId, string path, int outcome, DateTimeOffset completedAt, CancellationToken token)
    {
        EventTimelineEntry entry = new("yara", completedAt, deviceId, "device", $"YARA 掃描：{path}",
            $"掃描 {scanId:D}；結果 {outcome}", $"/devices/{deviceId:D}/yara-scans?scan={scanId:D}");
        ServiceWork work = new(EventTimelineWork.Kind, JsonSerializer.Serialize(new EventTimelineDelivery(scanId, entry)));
        await writer.WriteAsync(new ServiceEvent(Guid.CreateVersion7(), work.Kind, work.Payload), db, token);
    }
}
