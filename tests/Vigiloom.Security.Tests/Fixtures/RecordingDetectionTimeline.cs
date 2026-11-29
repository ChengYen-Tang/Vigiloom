using Vigiloom.Contracts.Events;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Tests.Fixtures;

internal sealed class RecordingDetectionTimeline : IDetectionTimelineWriter
{
    public List<EventTimelineEntry> Entries { get; } = [];
    public Task WriteAsync(SecurityAnalysisDbContext db, IReadOnlyList<EventTimelineEntry> entries, CancellationToken token)
    {
        Entries.AddRange(entries);
        return Task.CompletedTask;
    }
}

internal sealed class FailingDetectionTimeline : IDetectionTimelineWriter
{
    public Task WriteAsync(SecurityAnalysisDbContext db, IReadOnlyList<EventTimelineEntry> entries, CancellationToken token) =>
        throw new InvalidOperationException("Simulated timeline failure.");
}
