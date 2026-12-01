using System.Text.Json;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security;

internal sealed class YaraScanNotifier(EventOutbox writer) : IYaraScanNotifier
{
    public async Task NotifyAsync(SecurityAnalysisDbContext db, Guid agentId, CancellationToken token) =>
        await writer.WriteAsync(new ServiceEvent(Guid.CreateVersion7(), nameof(YaraScanChanged),
            JsonSerializer.Serialize(new YaraScanChanged(agentId))), db, token);
}
