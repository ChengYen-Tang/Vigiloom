using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Microsoft.EntityFrameworkCore.Storage;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Trace.V1;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Commits all accepted trace groups in one transaction and admits quota once.</summary>
internal sealed class TraceExport(IDbContextFactory<ServiceObservabilityDbContext> contexts, ICandidateObserver candidates, ITraceTimelineSink? timeline = null, DiagnosticBuffer? diagnostics = null)
{
    private const int MaximumRequestBytes = 4 * 1024 * 1024;
    private const int MaximumGroups = 256;
    private const int MaximumSpans = 10_000;
    private sealed record Group(ResourceSpans Resource, ScopeSpans Scope, ResourceIdentity Identity);

    internal async Task<ExportResult> WriteAsync(Guid authenticatedSourceId, ExportTraceServiceRequest request, CancellationToken token, byte[]? version = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (authenticatedSourceId.Version != 7 || request.CalculateSize() > MaximumRequestBytes ||
            request.ResourceSpans.Sum(x => (long)x.ScopeSpans.Count) > MaximumGroups ||
            request.ResourceSpans.Sum(x => x.ScopeSpans.Sum(y => (long)y.Spans.Count)) > MaximumSpans) return new(ExportStatus.Invalid, 0);
        long rejected = 0;
        List<Group> groups = new();
        foreach (ResourceSpans? resource in request.ResourceSpans)
        {
            if (!ResourceIdentity.TryRead(resource.Resource, out ResourceIdentity? identity) || identity is null)
            { rejected += resource.ScopeSpans.Sum(x => (long)x.Spans.Count); continue; }
            foreach (ScopeSpans? scope in resource.ScopeSpans)
            {
                if (scope.Spans.Count == 0) continue;
                if (!TraceIngestion.ValidGroup(resource, scope)) rejected += scope.Spans.Count;
                else groups.Add(new(resource, scope, identity));
            }
        }
        ServiceKey[] keys = BatchAuthorization.Order(groups.Select(x => x.Identity));
        foreach (ServiceKey? key in keys)
        {
            CandidateObservation observation = version is null
                ? await candidates.ObserveAsync(authenticatedSourceId, key.Name, key.Environment, key.Name, token, key.Namespace)
                : await candidates.ObserveAsync(new AuthenticatedSource(authenticatedSourceId, version), key.Name, key.Environment, key.Name, token, key.Namespace);
            if (observation is CandidateObservation.Busy or CandidateObservation.CapacityReached)
                return new(ExportStatus.Retry, 0, TimeSpan.FromMinutes(1));
            if (observation is CandidateObservation.SourceUnavailable) return new(ExportStatus.Unauthorized, 0);
        }
        if (groups.Count == 0) return new(rejected == 0 ? ExportStatus.Complete : ExportStatus.Partial, rejected);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        System.Data.Common.DbConnection connection = db.Database.GetDbConnection();
        System.Data.Common.DbTransaction transaction = tx.GetDbTransaction();
        BatchAuthorizationResult authorization = await BatchAuthorization.LockAsync(db, tx, authenticatedSourceId, keys, token, version);
        if (authorization.SourceUnavailable) return new(ExportStatus.Unauthorized, 0);
        BatchInstances? instances = authorization.Instances;
        if (instances is null) return new(ExportStatus.Retry, 0);
        DateTimeOffset received = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        List<TraceSource> quota = new();
        bool serviceNotAuthorized = false;
        List<(Group Group, InstanceResolution Instance)> accepted = [];
        List<(Guid ServiceId, DiagnosticBatch Batch)> buffered = [];
        StabilityOptions? policy = diagnostics is null ? null :
            await StabilityPolicy.CurrentAsync(db, diagnostics.Options, token);
        foreach (Group group in groups)
        {
            ServiceKey key = ServiceKey.From(group.Identity);
            ServiceReceptionBinding? binding = instances.GetBinding(key);
            if (binding is null)
            { rejected += group.Scope.Spans.Count; serviceNotAuthorized = true; continue; }
            if (TraceIngestion.CheckTimes(group.Scope, binding.ApprovedAt, received) != TraceIngestionStatus.Accepted)
            { rejected += group.Scope.Spans.Count; continue; }
            InstanceResolution instance = await instances.ResolveAsync(key, group.Identity.InstanceId, token);
            if (instance.Status is InstanceResolutionStatus.Busy or InstanceResolutionStatus.CapacityReached) return new(ExportStatus.Retry, 0);
            if (instance.Status is not (InstanceResolutionStatus.Resolved or InstanceResolutionStatus.Unidentified))
            { rejected += group.Scope.Spans.Count; continue; }
            accepted.Add((group, instance));
            quota.Add(new(authenticatedSourceId, binding.ServiceId, group.Scope.Spans.Count));
        }
        if (quota.Count > 0)
        {
            TraceAdmission? charge = await TraceAdmission.PrepareAsync(connection, transaction, quota, token);
            if (charge is null) return new(ExportStatus.BatchTooLarge, 0);

            HashSet<(Guid ServiceId, ByteString TraceId)> retained = [];
            if (diagnostics is not null)
                foreach ((Group group, InstanceResolution instance) in accepted)
                    foreach (Span span in group.Scope.Spans)
                        if (TraceEvidence.ShouldRetain(span)) retained.Add((instance.Service!.ServiceId, span.TraceId));

            Dictionary<(Guid ServiceId, Guid? InstanceId), List<Span>>? timelineSpans = timeline is null ? null : [];
            List<TraceWriteGroup> stored = new(accepted.Count);
            foreach ((Group group, InstanceResolution instance) in accepted)
            {
                Guid serviceId = instance.Service!.ServiceId;
                ScopeSpans durable = group.Scope;
                if (diagnostics is not null)
                {
                    ExportTraceServiceRequest payload = new()
                    {
                        ResourceSpans = { new ResourceSpans { Resource = group.Resource.Resource,
                            SchemaUrl = group.Resource.SchemaUrl, ScopeSpans = { group.Scope } } }
                    };
                    buffered.Add((serviceId, new(DiagnosticSignal.Trace, instance.InstanceId, payload.ToByteArray())));
                    durable = new() { Scope = group.Scope.Scope, SchemaUrl = group.Scope.SchemaUrl };
                    foreach (Span span in group.Scope.Spans)
                        if (retained.Contains((serviceId, span.TraceId))) durable.Spans.Add(span);
                }
                if (durable.Spans.Count == 0) continue;
                stored.Add(new(group.Resource, durable, instance));
                if (timelineSpans is not null)
                {
                    (Guid, Guid?) owner = (serviceId, instance.InstanceId);
                    if (!timelineSpans.TryGetValue(owner, out List<Span>? important))
                        timelineSpans.Add(owner, important = []);
                    important.AddRange(durable.Spans.Where(TraceEvidence.ShouldRetain));
                }
            }
            TraceContext[] traceContexts = await TraceIngestion.ResolveContextsAsync(db, stored, token);
            if (timeline is not null && timelineSpans is not null)
                foreach (((Guid serviceId, Guid? instanceId), List<Span> spans) in timelineSpans)
                    if (spans.Count > 0) await timeline.RecordAsync(serviceId, instanceId, spans, connection, transaction, token);
            await TraceIngestion.StoreSpansAsync(db, stored, traceContexts, received, token);
            LogAdmissionResult admission = await charge.ChargeAsync(token);
            if (admission.Status != LogAdmissionStatus.Accepted) return new(ExportStatus.Retry, 0, admission.RetryAfter);
            await tx.CommitAsync(token);
        }
        if (diagnostics is not null && buffered.Count > 0)
            await diagnostics.AppendExportAsync(buffered, received, policy, token);
        return new(rejected == 0 ? ExportStatus.Complete : ExportStatus.Partial, rejected, ServiceNotAuthorized: serviceNotAuthorized);
    }
}
