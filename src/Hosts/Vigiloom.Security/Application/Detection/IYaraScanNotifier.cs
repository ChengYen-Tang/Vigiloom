using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Detection;

public interface IYaraScanNotifier
{
    Task NotifyAsync(SecurityAnalysisDbContext db, Guid agentId, CancellationToken token);
}
