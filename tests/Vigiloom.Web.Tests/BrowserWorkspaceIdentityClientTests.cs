using Vigiloom.Contracts.Workspace;
using Vigiloom.Web.Client.Components;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class BrowserWorkspaceIdentityClientTests
{
    [TestMethod]
    public async Task GetAsync_PropagatesCancellationToTheHttpRequest()
    {
        WaitingHandler handler = new();
        using HttpClient http = new(handler) { BaseAddress = new Uri("https://localhost/") };
        Type? type = typeof(TimeSeriesChart).Assembly.GetType("Vigiloom.Web.Client.Services.BrowserWorkspaceIdentityClient", throwOnError: true)!;
        IWorkspaceIdentityClient client = (IWorkspaceIdentityClient)Activator.CreateInstance(type, http)!;
        using CancellationTokenSource cancellation = new();
        Task<WorkspaceIdentity?> pending = client.GetAsync(cancellation.Token);
        await handler.Started.Task;
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("An infinite delay cannot complete without cancellation.");
        }
    }
}
