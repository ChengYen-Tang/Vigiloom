using Vigiloom.Contracts.Intelligence;
using System.Buffers;
using Microsoft.EntityFrameworkCore;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence;


/// <summary>Imports an administrator-supplied KEV-format snapshot without asserting upstream authenticity.</summary>
public sealed class KevOfflineImport(IDbContextFactory<SecurityAnalysisDbContext> contexts,
    IOperationAuditWriter<OperationAudit> audit, TimeProvider clock)
{
    public async Task<KevOfflineImportResult> ImportAsync(Guid sourceId, Stream input, Guid actorId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (sourceId == Guid.Empty || actorId == Guid.Empty || !input.CanRead) throw new ArgumentException("Invalid import input.");
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        int? limit = await db.IntelligenceSources.AsNoTracking().Where(x => x.Id == sourceId && x.Key == "cisa-kev" && x.Enabled)
            .Select(x => (int?)x.MaximumBytes).SingleOrDefaultAsync(token);
        if (limit is null) return KevOfflineImportResult.Unavailable;
        await using IntelligenceRefreshLease? lease = await IntelligenceRefreshLease.TryAcquireAsync(contexts, sourceId, token);
        if (lease is null) return KevOfflineImportResult.Busy;
        int maximumBytes = Math.Min(limit.Value, 64 * 1024 * 1024);
        if (input.CanSeek)
        {
            long remaining = input.Length - input.Position;
            if (remaining <= 0 || remaining > maximumBytes) return KevOfflineImportResult.Invalid;
            byte[] content = GC.AllocateUninitializedArray<byte>(checked((int)remaining));
            try { await input.ReadExactlyAsync(content, token); }
            catch (EndOfStreamException) { return KevOfflineImportResult.Invalid; }
            return await ImportContentAsync(sourceId, content, actorId, token);
        }
        using MemoryStream output = new();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) != 0)
            {
                if (output.Length + read > maximumBytes) return KevOfflineImportResult.Invalid;
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        if (output.Length == 0) return KevOfflineImportResult.Invalid;
        return await ImportContentAsync(sourceId, output.ToArray(), actorId, token);
    }

    private async Task<KevOfflineImportResult> ImportContentAsync(Guid sourceId, byte[] content, Guid actorId, CancellationToken token) =>
        await new KevUpdate(contexts, null, clock).ImportAsync(sourceId, content, actorId, audit, token) switch
        {
            KevUpdateResult.Staged or KevUpdateResult.Unchanged => KevOfflineImportResult.Imported,
            KevUpdateResult.Failed => KevOfflineImportResult.Invalid,
            KevUpdateResult.Busy => KevOfflineImportResult.Busy,
            KevUpdateResult.Conflict => KevOfflineImportResult.Conflict,
            _ => KevOfflineImportResult.Unavailable
        };
}
