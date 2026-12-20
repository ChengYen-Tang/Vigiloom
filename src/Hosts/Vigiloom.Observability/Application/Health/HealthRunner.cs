using System.Net;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Runs a bounded group of centrally leased application health checks.</summary>
public sealed class HealthRunner(IDbContextFactory<ServiceObservabilityDbContext> contexts, TimeProvider clock,
    IEnumerable<IHealthTransitionSink>? transitionSinks = null, ChangeSignals? changes = null) : IDisposable
{
    private const int Concurrency = 16;
    private readonly HealthStore store = new(contexts, transitionSinks);
    private readonly HealthTransportPool transport = new();
    private readonly SemaphoreSlim policyGate = new(1, 1);
    private Guid? policyId;
    private long policyGeneration, transportGeneration;
    private byte[]? policyVersion;

    public async Task RunOnceAsync(CancellationToken token)
    {
        HealthNetworkSnapshot? network;
        network = await RefreshPolicyAsync(token);
        if (network is null) return;
        IReadOnlyList<HealthLease> leases = await store.ClaimAsync(Concurrency, token);
        await Parallel.ForEachAsync(leases, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = token },
            async (lease, cancellationToken) =>
            {
                HealthWork? work = await store.LoadAsync(lease, cancellationToken);
                if (work is null || !Uri.TryCreate(work.Endpoint, UriKind.Absolute, out Uri? endpoint))
                {
                    await store.DeferAsync(lease, 60, cancellationToken);
                    return;
                }
                if (!await store.IsNetworkCurrentAsync(network, cancellationToken))
                {
                    await store.DeferAsync(lease, 1, cancellationToken);
                    return;
                }
                DateTimeOffset databaseStart = await store.NowAsync(cancellationToken);
                long monotonicStart = clock.GetTimestamp();
                VersionedHealthProbeResult result = await transport.ReadAsync(network.TransportGeneration, endpoint, TimeSpan.FromSeconds(work.TimeoutSeconds), cancellationToken);
                DateTimeOffset observedAt = databaseStart + clock.GetElapsedTime(monotonicStart);
                if (result.Result.Failure == HealthProbeFailure.PolicyChanged)
                {
                    await store.DeferAsync(lease, 1, cancellationToken);
                    return;
                }
                HealthObservationKind kind = result.Result switch
                {
                    { Health: ReportedHealth.Healthy } => HealthObservationKind.Healthy,
                    { Health: ReportedHealth.Degraded } => HealthObservationKind.Degraded,
                    { Health: ReportedHealth.Unhealthy } => HealthObservationKind.Unhealthy,
                    { Failure: HealthProbeFailure.Timeout } => HealthObservationKind.Timeout,
                    { Failure: HealthProbeFailure.Transport } => HealthObservationKind.TransportError,
                    { Failure: HealthProbeFailure.NetworkDenied } => HealthObservationKind.NetworkDenied,
                    _ => HealthObservationKind.InvalidResponse
                };
                if (!await store.CommitAsync(work, network, kind, observedAt, cancellationToken))
                    await store.DeferAsync(lease, 5, cancellationToken);
                else changes?.Mark(ChangeArea.Application);
            });
    }

    /// <summary>Refreshes allowed networks independently of active health requests.</summary>
    public async Task RefreshNetworkPolicyAsync(CancellationToken token) => await RefreshPolicyAsync(token);

    /// <summary>Closes stale state intervals even when no fresh probe arrives.</summary>
    public Task ExpireStaleAsync(CancellationToken token) => store.ExpireDueAsync(token);

    private async Task<HealthNetworkSnapshot?> RefreshPolicyAsync(CancellationToken token)
    {
        await policyGate.WaitAsync(token);
        try
        {
            HealthNetworkSnapshot? network;
            try { network = await store.NetworkAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { InvalidatePolicy(); throw; }
            if (network is null || network.Networks.Count == 0)
            {
                InvalidatePolicy();
                return null;
            }
            if (policyId == network.Id && network.Generation < policyGeneration)
            {
                InvalidatePolicy();
                return null;
            }
            if (policyId != network.Id || policyGeneration != network.Generation ||
                policyVersion is null || !policyVersion.AsSpan().SequenceEqual(network.Version))
            {
                transport.ApplyPolicy(checked(++transportGeneration), network.Networks.Select(IPNetwork.Parse).ToArray());
                policyId = network.Id;
                policyGeneration = network.Generation;
                policyVersion = network.Version;
            }
            return network with { TransportGeneration = transportGeneration };
        }
        finally { policyGate.Release(); }
    }

    private void InvalidatePolicy()
    {
        if (policyId is null) return;
        transport.ApplyPolicy(checked(++transportGeneration), []);
        policyId = null;
        policyGeneration = 0;
        policyVersion = null;
    }

    public void Dispose()
    {
        transport.Dispose();
        policyGate.Dispose();
    }
}
