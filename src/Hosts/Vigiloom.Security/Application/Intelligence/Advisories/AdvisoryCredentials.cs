using System.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence.Advisories;


/// <summary>Manages a protected optional GitHub token without returning it to callers.</summary>
public sealed class AdvisoryCredentials(IDbContextFactory<SecurityAnalysisDbContext> contexts,
    IOperationAuditWriter<OperationAudit> audit, IDataProtectionProvider protection, TimeProvider clock)
{
    internal const string ProtectionPurpose = "Vigiloom.Intelligence.GitHubCredential.v1";

    public static bool Valid(AdvisoryCredentialUpdate? input) => IntelligenceInputValidation.Valid(input);

    public async Task<AdvisoryCredentialResult> UpdateAsync(Guid sourceId, AdvisoryCredentialUpdate input, Guid actorId, CancellationToken token)
    {
        if (sourceId == Guid.Empty || actorId == Guid.Empty || !Valid(input)) return AdvisoryCredentialResult.Conflict;
        byte[] version;
        try { version = Convert.FromBase64String(input.Version); }
        catch (FormatException) { return AdvisoryCredentialResult.Conflict; }
        if (version.Length != 8) return AdvisoryCredentialResult.Conflict;
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        Domain.Intelligence.IntelligenceSource? source = await db.IntelligenceSources
            .FromSqlInterpolated($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceId}")
            .SingleOrDefaultAsync(token);
        if (source is null || source.Key != "github-reviewed") return AdvisoryCredentialResult.NotFound;
        if (!source.Version.AsSpan().SequenceEqual(version)) return AdvisoryCredentialResult.Conflict;
        if (input.Clear && source.ProtectedCredential is null) return AdvisoryCredentialResult.Unchanged;
        source.ProtectedCredential = input.Clear ? null : protection.CreateProtector(ProtectionPurpose).Protect(input.Credential!);
        source.LastCheckedAt = null;
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actorId, sourceId, clock.GetUtcNow().ToUniversalTime(), new AdvisoryCredentialChanged(!input.Clear)), token);
        await transaction.CommitAsync(token);
        return AdvisoryCredentialResult.Updated;
    }
}
