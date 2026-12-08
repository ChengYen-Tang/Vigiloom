namespace Vigiloom.Observability.Application.Health;

internal readonly record struct HealthAggregate(EvaluatedHealth State, int Participants, int Unknown);

/// <summary>Aggregates explicitly configured targets without treating missing evidence as healthy.</summary>
internal static class HealthAggregation
{
    internal static HealthAggregate Combine(IEnumerable<EvaluatedHealth> states)
    {
        int total = 0;
        int unknown = 0;
        int healthy = 0;
        int unhealthy = 0;
        int degraded = 0;
        foreach (EvaluatedHealth state in states)
        {
            total++;
            switch (state)
            {
                case EvaluatedHealth.Unknown: unknown++; break;
                case EvaluatedHealth.Healthy: healthy++; break;
                case EvaluatedHealth.Degraded: degraded++; break;
                case EvaluatedHealth.Unhealthy: unhealthy++; break;
                default: throw new ArgumentOutOfRangeException(nameof(states), "Unknown health state.");
            }
        }
        EvaluatedHealth aggregate = degraded > 0 || (healthy > 0 && unhealthy > 0) ? EvaluatedHealth.Degraded
            : total == 0 || unknown > 0 ? EvaluatedHealth.Unknown
            : unhealthy > 0 ? EvaluatedHealth.Unhealthy : EvaluatedHealth.Healthy;
        return new(aggregate, total, unknown);
    }
}
