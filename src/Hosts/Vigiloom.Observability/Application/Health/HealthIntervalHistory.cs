using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

internal static class HealthIntervalHistory
{
    internal const byte MissingEvidence = 8;

    internal static IQueryable<Entry> Read(ServiceObservabilityDbContext db) =>
        from interval in db.HealthStateIntervals.AsNoTracking()
        join target in db.HealthTargets.AsNoTracking() on interval.TargetId equals target.Id
        join service in db.Services.AsNoTracking() on target.ServiceId equals service.Id
        where !service.IsSelf || target.InstanceId != null
        select new Entry
        {
            Interval = interval,
            Target = target,
            State = service.IsSelf && interval.State == (byte)EvaluatedHealth.Unknown && interval.Reason == MissingEvidence
                ? EvaluatedHealth.Unhealthy : (EvaluatedHealth)interval.State
        };

    internal sealed class Entry
    {
        public required HealthStateInterval Interval { get; init; }
        public required HealthTarget Target { get; init; }
        public EvaluatedHealth State { get; init; }
    }
}
