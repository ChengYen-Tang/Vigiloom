using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
namespace Vigiloom.Security.Application.Contracts;

public sealed record SigmaSelectedContent(SigmaAvailability Availability, IReadOnlyList<SigmaSourceContent> Rules);

public interface ISigmaCatalog
{
    const int MaximumSelectedRules = 4;

    Task<SigmaSnapshot> GetActiveAsync(CancellationToken cancellationToken);
    Task<SigmaSourcePage> ReadPageAsync(SigmaSnapshot selection, string? afterPath, CancellationToken cancellationToken);
    Task<SigmaSourceContent> ReadRuleAsync(SigmaSnapshot selection, string path, CancellationToken cancellationToken);
    Task<SigmaSelectedContent> ReadSelectedRulesAsync(SigmaSnapshot selection, string[] paths, CancellationToken cancellationToken);
    Task<SigmaSourceContentPage> ReadContentPageAsync(SigmaSnapshot selection, string? afterPath, CancellationToken cancellationToken);
}
