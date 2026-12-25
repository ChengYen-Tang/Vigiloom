using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Web.Workspace;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class WorkspaceFanoutTests(TestContext context)
{
    [TestMethod]
    [DataRow(16)]
    [DataRow(128)]
    [DataRow(256)]
    [DoNotParallelize]
    [TestCategory("Integration")]
    public async Task ReadersAndAdministratorsReceiveOnlyTheirTopicsAcrossRelays(int streams)
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_CAPACITY_GARNET");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("An isolated Garnet instance is required.");
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(45));
        CancellationToken token = stop.Token;
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["ConnectionStrings:Garnet"] = address;
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddChangeSignals(builder.Configuration, listen: true);
        await using WebApplication listener = builder.Build();
        listener.MapGet("/changes/{admin:bool}", (bool admin, HttpContext http, ChangeSignals signals) =>
        {
            string role = admin ? WorkspaceAccess.Administrator : WorkspaceAccess.ReadOnly;
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));
            return WorkspaceChanges.Stream(http, signals);
        });
        // The listener subscribes before publishing its own pending signals.
        ChangeSignals receiver = listener.Services.GetRequiredService<ChangeSignals>();
        TaskCompletionSource subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Ready(ChangeArea _) => subscribed.TrySetResult();
        receiver.Received += Ready;
        receiver.Mark(ChangeArea.Speed);
        await listener.StartAsync(token);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddChangeSignals(builder.Configuration);
        await using ServiceProvider publisher = services.BuildServiceProvider();
        IHostedService relay = publisher.GetRequiredService<IHostedService>();
        ChangeSignals source = publisher.GetRequiredService<ChangeSignals>();
        HttpResponseMessage?[] responses = new HttpResponseMessage?[streams];
        StreamReader?[] readers = new StreamReader?[streams];
        try
        {
            await subscribed.Task.WaitAsync(token);
            receiver.Received -= Ready;
            // A single connection pool for the entire loopback run.
            using HttpClient client = new() { BaseAddress = new Uri(listener.Urls.Single()), Timeout = TimeSpan.FromSeconds(15) };
            int[] indices = Enumerable.Range(0, streams).ToArray();
            await Task.WhenAll(indices.Select(async index =>
            {
                HttpResponseMessage response = await client.GetAsync($"/changes/{index % 2 == 0}", HttpCompletionOption.ResponseHeadersRead, token);
                responses[index] = response;
                response.EnsureSuccessStatusCode();
                StreamReader reader = new(await response.Content.ReadAsStreamAsync(token));
                readers[index] = reader;
                Assert.AreEqual("ready", await DataAsync(reader, token));
            }));

            // Fill one relay interval deterministically before starting the publisher.
            Stopwatch elapsed = Stopwatch.StartNew();
            Parallel.For(0, 50000, i => source.Mark(i % 2 == 0 ? ChangeArea.Host : ChangeArea.Settings));
            await relay.StartAsync(token);
            await VerifyAsync(ChangeArea.Host, ChangeArea.Settings);
            elapsed.Restart();
            source.Mark(ChangeArea.Ping | ChangeArea.AgentSettings);
            await VerifyAsync(ChangeArea.Ping, ChangeArea.AgentSettings);

            async Task VerifyAsync(ChangeArea visible, ChangeArea restricted)
            {
                double[] times = await Task.WhenAll(indices.Select(async index =>
                {
                    ChangeArea expected = index % 2 == 0 ? visible | restricted : visible;
                    string data = await DataAsync(readers[index]!, token);
                    Assert.AreEqual(expected, Enum.Parse<ChangeArea>(data));
                    return elapsed.Elapsed.TotalMilliseconds;
                }));
                Array.Sort(times);
                context.WriteLine($"streams={streams} area={visible} p50={times[streams / 2]:F2} p95={times[streams * 95 / 100]:F2} " +
                    $"p99={times[streams * 99 / 100]:F2} max={times[^1]:F2} ms");
            }
        }
        finally
        {
            foreach (StreamReader? reader in readers) reader?.Dispose();
            foreach (HttpResponseMessage? response in responses) response?.Dispose();
            await relay.StopAsync(CancellationToken.None);
            await listener.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<string> DataAsync(StreamReader reader, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
            if (line.StartsWith("data:", StringComparison.Ordinal)) return line[5..].Trim();
        throw new EndOfStreamException("Stream stopped before the expected update.");
    }
}
