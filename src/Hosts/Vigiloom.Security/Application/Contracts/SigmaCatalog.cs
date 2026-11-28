using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
namespace Vigiloom.Security.Application.Contracts;

public interface ISigmaCatalog
{
    Task<SigmaSnapshot> GetActiveAsync(CancellationToken cancellationToken);
    Task<SigmaSourcePage> ReadPageAsync(SigmaSnapshot selection, string? afterPath, CancellationToken cancellationToken);
    Task<SigmaSourceContent> ReadRuleAsync(SigmaSnapshot selection, string path, CancellationToken cancellationToken);
    Task<SigmaSourceContentPage> ReadContentPageAsync(SigmaSnapshot selection, string? afterPath, CancellationToken cancellationToken);
}
