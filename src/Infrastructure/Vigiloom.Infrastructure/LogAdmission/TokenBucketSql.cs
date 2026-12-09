using System.Data.Common;

namespace Vigiloom.Infrastructure.LogAdmission;

/// <summary>Shared SQL calculation for a requested debit joined to an optional stored bucket.</summary>
public static class TokenBucketSql
{
    // Both services supply limits(Capacity, Rate, Needed), bucket, @now, @version, and @updatedAt.
    public const string CalculateDebit = """
        CROSS APPLY (VALUES (
            CASE WHEN bucket.PolicyVersion <> @version AND @updatedAt > bucket.LastRefill
                 THEN @updatedAt ELSE COALESCE(bucket.LastRefill, @now) END,
            CASE WHEN bucket.Microtokens < limits.Capacity THEN bucket.Microtokens ELSE limits.Capacity END
        )) currentState(LastRefill, Tokens)
        CROSS APPLY (VALUES (
            CASE WHEN @now > currentState.LastRefill THEN DATEDIFF_BIG(microsecond, currentState.LastRefill, @now)
                 - CASE WHEN DATEPART(nanosecond, @now) % 1000 < DATEPART(nanosecond, currentState.LastRefill) % 1000 THEN 1 ELSE 0 END
                 ELSE 0 END,
            CASE WHEN @now < currentState.LastRefill THEN DATEDIFF_BIG(microsecond, @now, currentState.LastRefill)
                 + CASE WHEN DATEPART(nanosecond, @now) % 1000 < DATEPART(nanosecond, currentState.LastRefill) % 1000 THEN 1 ELSE 0 END
                 ELSE 0 END
        )) elapsed(RefillTime, FutureWait)
        CROSS APPLY (VALUES (
            CASE WHEN elapsed.RefillTime >= (limits.Capacity - currentState.Tokens + limits.Rate - 1) / limits.Rate
                 THEN limits.Capacity ELSE currentState.Tokens + elapsed.RefillTime * limits.Rate END,
            CASE WHEN @now > currentState.LastRefill THEN @now ELSE currentState.LastRefill END
        )) refill(Tokens, LastRefill)
        CROSS APPLY (VALUES (
            refill.Tokens - limits.Needed,
            refill.LastRefill,
            CASE WHEN refill.Tokens >= limits.Needed THEN 0
                 ELSE (limits.Needed - refill.Tokens + limits.Rate - 1) / limits.Rate + elapsed.FutureWait END
        )) calculated(Remaining, LastRefill, RetryMicroseconds)
        """;

    public static async Task<LogAdmissionResult> ExecuteDebitAsync(DbCommand command, CancellationToken token)
    {
        object? value = await command.ExecuteScalarAsync(token);
        return value switch
        {
            -2L => new(LogAdmissionStatus.BatchTooLarge),
            -1L => new(LogAdmissionStatus.Busy),
            0L => new(LogAdmissionStatus.Accepted),
            long retry when retry > 0 => new(LogAdmissionStatus.RateLimited, TimeSpan.FromTicks(retry * 10)),
            _ => throw new InvalidOperationException("The quota command did not return a valid result.")
        };
    }
}
