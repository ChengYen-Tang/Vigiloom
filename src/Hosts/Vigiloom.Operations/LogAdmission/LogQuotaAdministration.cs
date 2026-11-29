using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.LogAdmission.Persistence;

namespace Vigiloom.Operations.LogAdmission;

public sealed class LogQuotaAdministration(IDbContextFactory<LogAdmissionDbContext> contexts)
{
    public Task<LogQuotaSnapshot> GetAsync(CancellationToken token) => QuotaPolicyStore.GetLogAsync(contexts, token);
    public Task<LogQuotaSnapshot?> UpdateAsync(LogQuotaValues values, string version, Guid actor,
        Func<DbConnection, DbTransaction, LogQuotaChange, CancellationToken, Task> audit, CancellationToken token) =>
        QuotaPolicyStore.UpdateLogAsync(contexts, values, version, actor, audit, token);
}
