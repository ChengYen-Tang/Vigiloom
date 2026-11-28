using Vigiloom.Contracts.Events;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

public interface IDetectionTimelineWriter
{
    Task WriteAsync(SecurityAnalysisDbContext db, IReadOnlyList<EventTimelineEntry> entries, CancellationToken token);
}
