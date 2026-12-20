using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

public interface IYaraTimelineWriter
{
    Task RecordAsync(SecurityAnalysisDbContext db, Guid scanId, Guid deviceId, string path, int outcome, DateTimeOffset completedAt, CancellationToken token, bool matched = false);
}
