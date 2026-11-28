using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Infrastructure.LogAdmission.Persistence;

namespace Vigiloom.Observability;

public sealed class TraceQuotaAdministration(IDbContextFactory<LogAdmissionDbContext> contexts)
{
    public Task<LogQuotaSnapshot> GetAsync(CancellationToken token) => QuotaPolicyStore.GetTraceAsync(contexts, token);
    public Task<LogQuotaSnapshot?> UpdateAsync(LogQuotaValues values, string version, Guid actor,
        Func<DbConnection, DbTransaction, LogQuotaChange, CancellationToken, Task> audit, CancellationToken token) =>
        QuotaPolicyStore.UpdateTraceAsync(contexts, values, version, actor, audit, token);
}
