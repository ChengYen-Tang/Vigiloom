using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Logs.V1;
using Vigiloom.Contracts.Operations;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Telemetry.Stability;

namespace Vigiloom.Observability.Application.Telemetry;

public enum ExportStatus { Complete, Partial, Retry, Invalid, BatchTooLarge, Unauthorized }
public sealed record ExportResult(ExportStatus Status, long Rejected, TimeSpan? RetryAfter = null, bool ServiceNotAuthorized = false, bool MetricWindowPruned = false);

/// <summary>Atomically commits all accepted groups in an OTLP Log request.</summary>
internal sealed class LogExport(IDbContextFactory<ServiceObservabilityDbContext> contexts, ICandidateObserver candidates,
    IApplicationLogDelivery delivery, DiagnosticBuffer? diagnostics = null)
{
    private const int MaximumRequestBytes = 4 * 1024 * 1024;
    private const int MaximumGroups = 256;
    private const int MaximumRecords = 10_000;
    private sealed record Group(ResourceLogs Resource, ScopeLogs Scope, ResourceIdentity Identity);

    private sealed class SourceLogs
    {
        public Dictionary<ResourceLogs, List<ApplicationLogScope>> Resources { get; } = new(ReferenceEqualityComparer.Instance);
        public int Accepted { get; set; }
        public int Stored { get; set; }
    }

    internal async Task<ExportResult> WriteAsync(Guid? trustedSource, ExportLogsServiceRequest request, CancellationToken token, byte[]? version = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (trustedSource is { Version: not 7 } || request.CalculateSize() > MaximumRequestBytes ||
            request.ResourceLogs.Sum(x => (long)x.ScopeLogs.Count) > MaximumGroups ||
            request.ResourceLogs.Sum(x => x.ScopeLogs.Sum(y => (long)y.LogRecords.Count)) > MaximumRecords)
            return new(ExportStatus.Invalid, 0);
        long rejected = 0;
        List<Group> groups = new();
        foreach (ResourceLogs? resource in request.ResourceLogs)
        {
            if (!ResourceIdentity.TryRead(resource.Resource, out ResourceIdentity? identity) || identity is null)
            {
                rejected += resource.ScopeLogs.Sum(x => (long)x.LogRecords.Count);
                continue;
            }
            foreach (ScopeLogs? scope in resource.ScopeLogs)
            {
                if (scope.LogRecords.Count == 0) continue;
                if (!LogIngestion.ValidGroup(resource, scope)) rejected += scope.LogRecords.Count;
                else groups.Add(new(resource, scope, identity));
            }
        }
        ServiceKey[] keys = BatchAuthorization.Order(groups.Select(x => x.Identity));
        if (trustedSource is Guid sourceId &&
            await BatchAuthorization.ObserveAsync(candidates, sourceId, version, keys, token) is { } failure)
            return failure;
        if (groups.Count == 0) return new(rejected == 0 ? ExportStatus.Complete : ExportStatus.Partial, rejected);

        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        BatchAuthorizationResult authorization = await BatchAuthorization.LockAsync(db, tx, trustedSource, keys, token, version, diagnostics?.Options);
        if (authorization.SourceUnavailable) return new(ExportStatus.Unauthorized, 0);
        BatchInstances? instances = authorization.Instances;
        if (instances is null) return new(ExportStatus.Retry, 0);

        DateTimeOffset received = authorization.ReceivedAt;
        Dictionary<Guid, SourceLogs> sources = [];
        bool serviceNotAuthorized = false;
        List<(Guid ServiceId, DiagnosticBatch Batch)> buffered = [];
        StabilityOptions? policy = authorization.Policy;
        foreach (Group group in groups)
        {
            ServiceKey key = ServiceKey.From(group.Identity);
            ServiceReceptionBinding? binding = instances.GetBinding(key);
            if (binding is null)
            { rejected += group.Scope.LogRecords.Count; serviceNotAuthorized = true; continue; }
            if (LogIngestion.CheckTimes(group.Scope, binding.ApprovedAt, received) != LogIngestionStatus.Accepted)
            { rejected += group.Scope.LogRecords.Count; continue; }
            InstanceResolution instance = await instances.ResolveAsync(key, group.Identity.InstanceId, token);
            if (instance.Status is InstanceResolutionStatus.Busy or InstanceResolutionStatus.CapacityReached) return new(ExportStatus.Retry, 0);
            if (instance.Status is not (InstanceResolutionStatus.Resolved or InstanceResolutionStatus.Unidentified))
            { rejected += group.Scope.LogRecords.Count; continue; }
            if (!sources.TryGetValue(binding.SourceId, out SourceLogs? logs))
                sources.Add(binding.SourceId, logs = new());
            logs.Accepted += group.Scope.LogRecords.Count;
            (IReadOnlyList<ApplicationLogItem> items, ScopeLogs? recent) =
                LogRetention.Split(group.Scope, received, diagnostics is not null);
            if (recent is not null)
            {
                ExportLogsServiceRequest payload = new()
                {
                    ResourceLogs = { new ResourceLogs { Resource = group.Resource.Resource,
                        SchemaUrl = group.Resource.SchemaUrl, ScopeLogs = { recent } } }
                };
                buffered.Add((binding.ServiceId, new(DiagnosticSignal.Log, instance.InstanceId, payload.ToByteArray())));
            }
            if (items.Count == 0) continue;
            if (!logs.Resources.TryGetValue(group.Resource, out List<ApplicationLogScope>? scopes))
                logs.Resources.Add(group.Resource, scopes = []);
            scopes.Add(new ApplicationLogScope(binding.ServiceId, instance.InstanceId, group.Scope.Scope?.ToByteArray() ?? [],
                group.Scope.SchemaUrl, items));
            logs.Stored += items.Count;
        }
        if (sources.Count > 0)
        {
            ApplicationLogBatch[] batches = sources.Select(pair =>
                new ApplicationLogBatch(pair.Key, pair.Value.Resources.Select(entry =>
                    new ApplicationLogResource(entry.Key.Resource.ToByteArray(), entry.Key.SchemaUrl, entry.Value)).ToArray())
                { AdditionalRecordCount = pair.Value.Accepted - pair.Value.Stored }).ToArray();
            ApplicationLogBatch first = batches[0];
            LogReceipt receipt = batches.Length > 1
                ? await delivery.SendSourcesAsync(batches, token)
                : first.Resources.Count == 0
                    ? await delivery.ReserveAsync(new(first.SourceId, first.AdditionalRecordCount), token)
                    : await delivery.SendAsync(first, token);
            if (receipt.Status != LogReceiptStatus.Accepted)
                return receipt.Status switch
                {
                    LogReceiptStatus.BatchTooLarge => new(ExportStatus.BatchTooLarge, 0),
                    LogReceiptStatus.Invalid => new(ExportStatus.Invalid, 0),
                    _ => new(ExportStatus.Retry, 0, receipt.RetryAfter)
                };
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }
        if (diagnostics is not null && buffered.Count > 0)
            await diagnostics.AppendExportAsync(buffered, received, policy, token);
        return new(rejected == 0 ? ExportStatus.Complete : ExportStatus.Partial, rejected, ServiceNotAuthorized: serviceNotAuthorized);
    }
}
