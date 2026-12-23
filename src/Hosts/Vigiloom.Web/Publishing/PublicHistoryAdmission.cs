namespace Vigiloom.Web.Publishing;

/// <summary>Bounds concurrent anonymous history queries in this Web process.</summary>
internal sealed class PublicHistoryAdmission : IDisposable
{
    public PublicHistoryAdmission() : this(TimeSpan.FromSeconds(15), TimeProvider.System) { }
    internal PublicHistoryAdmission(TimeSpan timeout, TimeProvider clock) => (Timeout, Clock) = (timeout, clock);
    internal const int Capacity = 2;
    internal SemaphoreSlim Gate { get; } = new(Capacity, Capacity);
    internal TimeSpan Timeout { get; }
    internal TimeProvider Clock { get; }
    internal async Task<T?> ReadAsync<T>(Func<CancellationToken, Task<T?>> read, CancellationToken token) where T : class
    {
        if (!await Gate.WaitAsync(0, token)) throw new InvalidOperationException("Public history is busy.");
        try
        {
            using CancellationTokenSource timeout = new(Timeout, Clock);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            return await read(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Public history timed out."); }
        finally { Gate.Release(); }
    }

    public void Dispose() => Gate.Dispose();
}
