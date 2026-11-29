namespace Vigiloom.Updater.Core.Packages;

public sealed class PackageSourceRetryException(System.Net.HttpStatusCode status, TimeSpan retryAfter)
    : HttpRequestException("The package source requested a retry.", null, status)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}
