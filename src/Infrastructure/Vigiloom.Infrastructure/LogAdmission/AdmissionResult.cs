namespace Vigiloom.Infrastructure.LogAdmission;

public enum LogAdmissionStatus { Accepted, RateLimited, BatchTooLarge, Busy }
public sealed record LogAdmissionResult(LogAdmissionStatus Status, TimeSpan? RetryAfter = null);
