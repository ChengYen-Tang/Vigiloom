using Google.Protobuf;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenTelemetry.Proto.Trace.V1;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Vigiloom.Infrastructure.LogAdmission;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

internal enum TraceIngestionStatus { Accepted, Unauthorized, Invalid, BeforeApproval, FutureTimestamp, RetiredInstance, CapacityReached, Busy, RateLimited, BatchTooLarge }
internal sealed record TraceWriteGroup(ResourceSpans Resource, ScopeSpans Scope, InstanceResolution Binding);

/// <summary>Persists one authorized resource and scope group; transport and trace quota remain separate responsibilities.</summary>
internal sealed class TraceIngestion(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    private const int MaximumGroupBytes = 4 * 1024 * 1024;
    private const int MaximumContextBytes = 65_536;
    private const int MaximumSpanBytes = 262_144;
    // Six parameters per span plus four shared by the group, below SQL Server's 2,100-parameter limit.
    private const int SpansPerInsert = 256;

    internal async Task<TraceIngestionStatus> WriteAsync(Guid authenticatedSourceId, ResourceSpans resource,
        ScopeSpans scope, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(scope);
        if (authenticatedSourceId.Version != 7 || !ResourceIdentity.TryRead(resource.Resource, out ResourceIdentity? identity) || identity is null || !ValidGroup(resource, scope))
            return TraceIngestionStatus.Invalid;

        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        InstanceResolution? binding = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), authenticatedSourceId,
            identity.ServiceKey, identity.Environment, identity.InstanceId, token, identity.ServiceNamespace);
        if (binding.Status is not (InstanceResolutionStatus.Resolved or InstanceResolutionStatus.Unidentified))
            return binding.Status switch
            {
                InstanceResolutionStatus.Unauthorized => TraceIngestionStatus.Unauthorized,
                InstanceResolutionStatus.Retired => TraceIngestionStatus.RetiredInstance,
                InstanceResolutionStatus.CapacityReached => TraceIngestionStatus.CapacityReached,
                _ => TraceIngestionStatus.Busy
            };
        DateTimeOffset received = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        TraceIngestionStatus timing = CheckTimes(scope, binding.Service!.ApprovedAt, received);
        if (timing != TraceIngestionStatus.Accepted) return timing;
        TraceAdmission? charge = await TraceAdmission.PrepareAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
            [new(authenticatedSourceId, binding.Service.ServiceId, scope.Spans.Count)], token);
        if (charge is null) return TraceIngestionStatus.BatchTooLarge;
        TraceWriteGroup[] groups = [new(resource, scope, binding)];
        TraceContext[] shared = await ResolveContextsAsync(db, groups, token);
        await StoreSpansAsync(db, groups, shared, received, token);
        LogAdmissionResult admission = await charge.ChargeAsync(token);
        if (admission.Status != LogAdmissionStatus.Accepted)
            return admission.Status == LogAdmissionStatus.RateLimited ? TraceIngestionStatus.RateLimited : TraceIngestionStatus.Busy;
        await tx.CommitAsync(token);
        return TraceIngestionStatus.Accepted;
    }

    internal static bool ValidGroup(ResourceSpans resource, ScopeSpans scope)
    {
        if (resource.Resource is null || scope.Spans.Count is 0 or > 10_000 || scope.CalculateSize() > MaximumGroupBytes ||
            resource.Resource.CalculateSize() > MaximumContextBytes || (scope.Scope?.CalculateSize() ?? 0) > MaximumContextBytes ||
            resource.SchemaUrl.Length > 2048 || scope.SchemaUrl.Length > 2048)
            return false;
        foreach (Span? span in scope.Spans)
        {
            if (span.CalculateSize() > MaximumSpanBytes || !ValidId(span.TraceId, 16, false) ||
                !ValidId(span.SpanId, 8, false) || !ValidId(span.ParentSpanId, 8, true) ||
                span.StartTimeUnixNano == 0 || span.EndTimeUnixNano < span.StartTimeUnixNano ||
                !TryTime(span.StartTimeUnixNano, out _) || !TryTime(span.EndTimeUnixNano, out _))
                return false;
        }
        return true;
    }

    internal static TraceIngestionStatus CheckTimes(ScopeSpans scope, DateTimeOffset approvedAt, DateTimeOffset received)
    {
        if (received < approvedAt || scope.Spans.Any(span => TryTime(span.StartTimeUnixNano, out DateTimeOffset start) && start < approvedAt))
            return TraceIngestionStatus.BeforeApproval;
        if (scope.Spans.Any(span => TryTime(span.EndTimeUnixNano, out DateTimeOffset end) && end - received > TimeSpan.FromMinutes(5)))
            return TraceIngestionStatus.FutureTimestamp;
        return TraceIngestionStatus.Accepted;
    }

    internal static async Task<TraceContext[]> ResolveContextsAsync(ServiceObservabilityDbContext db, IReadOnlyList<TraceWriteGroup> groups,
        CancellationToken token)
    {
        if (groups.Count == 0) return [];
        TraceContext[] proposals = groups.Select(CreateContext).ToArray();
        static (Guid ServiceId, string Hash) Key(TraceContext context) => (context.ServiceId, Convert.ToHexString(context.ContentHash!));
        string keys = JsonSerializer.Serialize(proposals.Select(Key).Distinct().Select(key => new { key.ServiceId, key.Hash }));
        // Lock the requested service/hash ranges in the filtered index, including missing contexts.
        TraceContext[] existing = await db.TraceContexts.FromSql($"""
            SELECT context.* FROM OPENJSON({keys})
            WITH (ServiceId uniqueidentifier '$.ServiceId', Hash varchar(64) '$.Hash') requested
            INNER JOIN [service].[TraceContexts] context
                WITH (UPDLOCK, HOLDLOCK, INDEX(IX_TraceContexts_ServiceId_ContentHash), FORCESEEK)
                ON context.[ServiceId] = requested.ServiceId AND context.[ContentHash] = CONVERT(binary(32), requested.Hash, 2)
            WHERE context.[ContentHash] IS NOT NULL
            """).AsNoTracking().ToArrayAsync(token);
        Dictionary<(Guid ServiceId, string Hash), List<TraceContext>> contexts = existing
            .GroupBy(Key).ToDictionary(group => group.Key, group => group.ToList());
        TraceContext[] resolved = new TraceContext[groups.Count];
        for (int i = 0; i < groups.Count; i++)
        {
            TraceContext proposal = proposals[i];
            (Guid, string) key = Key(proposal);
            if (!contexts.TryGetValue(key, out List<TraceContext>? candidates)) contexts.Add(key, candidates = []);
            TraceContext? shared = candidates.Find(candidate => Matches(candidate, proposal));
            if (shared is null)
            {
                shared = proposal;
                candidates.Add(shared);
                db.TraceContexts.Add(shared);
            }
            resolved[i] = shared;
        }
        return resolved;
    }

    private static TraceContext CreateContext(TraceWriteGroup group)
    {
        TraceContext proposed = new()
        {
            ServiceId = group.Binding.Service!.ServiceId,
            ResourcePayload = group.Resource.Resource.ToByteArray(),
            ScopePayload = group.Scope.Scope?.ToByteArray() ?? [],
            ResourceSchemaUrl = group.Resource.SchemaUrl,
            ScopeSchemaUrl = group.Scope.SchemaUrl
        };
        proposed.ContentHash = TelemetryContextHash.Compute(proposed.ResourcePayload, proposed.ScopePayload,
            proposed.ResourceSchemaUrl, proposed.ScopeSchemaUrl);
        return proposed;
    }

    internal static async Task StoreSpansAsync(ServiceObservabilityDbContext db, IReadOnlyList<TraceWriteGroup> groups,
        TraceContext[] contexts, DateTimeOffset received, CancellationToken token)
    {
        if (groups.Count == 0) return;
        await db.SaveChangesAsync(token);
        await using DbBatch batch = db.Database.GetDbConnection().CreateBatch();
        batch.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        batch.Timeout = db.Database.GetCommandTimeout() ?? 30;
        for (int i = 0; i < groups.Count; i++)
        {
            TraceWriteGroup group = groups[i];
            for (int offset = 0; offset < group.Scope.Spans.Count; offset += SpansPerInsert)
            {
                token.ThrowIfCancellationRequested();
                DbBatchCommand insert = batch.CreateBatchCommand();
                insert.Parameters.Add(new SqlParameter("@service", SqlDbType.UniqueIdentifier) { Value = contexts[i].ServiceId });
                insert.Parameters.Add(new SqlParameter("@instance", SqlDbType.UniqueIdentifier) { Value = (object?)group.Binding.InstanceId ?? DBNull.Value });
                insert.Parameters.Add(new SqlParameter("@context", SqlDbType.BigInt) { Value = contexts[i].RowId });
                insert.Parameters.Add(new SqlParameter("@received", SqlDbType.DateTimeOffset) { Value = received });
                StringBuilder sql = new("""
                    INSERT INTO [service].[TraceSpans]
                        ([ServiceId], [InstanceId], [ContextId], [ReceivedAt], [StartedAt], [EndedAt], [TraceId], [SpanId], [ParentSpanId], [SpanPayload])
                    VALUES
                    """);
                int count = Math.Min(SpansPerInsert, group.Scope.Spans.Count - offset);
                for (int row = 0; row < count; row++)
                {
                    if (row > 0) sql.Append(',');
                    string ordinal = row.ToString(CultureInfo.InvariantCulture);
                    sql.Append($"(@service,@instance,@context,@received,@start{ordinal},@end{ordinal},@trace{ordinal},@span{ordinal},@parent{ordinal},@payload{ordinal})");
                    Span span = group.Scope.Spans[offset + row];
                    TryTime(span.StartTimeUnixNano, out DateTimeOffset start);
                    TryTime(span.EndTimeUnixNano, out DateTimeOffset end);
                    insert.Parameters.Add(new SqlParameter($"@start{ordinal}", SqlDbType.DateTimeOffset) { Value = start });
                    insert.Parameters.Add(new SqlParameter($"@end{ordinal}", SqlDbType.DateTimeOffset) { Value = end });
                    insert.Parameters.Add(new SqlParameter($"@trace{ordinal}", SqlDbType.Binary, 16) { Value = span.TraceId.ToByteArray() });
                    insert.Parameters.Add(new SqlParameter($"@span{ordinal}", SqlDbType.Binary, 8) { Value = span.SpanId.ToByteArray() });
                    insert.Parameters.Add(new SqlParameter($"@parent{ordinal}", SqlDbType.Binary, 8) { Value = span.ParentSpanId.IsEmpty ? DBNull.Value : span.ParentSpanId.ToByteArray() });
                    insert.Parameters.Add(new SqlParameter($"@payload{ordinal}", SqlDbType.VarBinary, -1) { Value = span.ToByteArray() });
                }
                insert.CommandText = sql.ToString();
                batch.BatchCommands.Add(insert);
            }
        }
        try { await batch.ExecuteNonQueryAsync(token); }
        catch (SqlException exception)
        {
            throw new DbUpdateException("Could not store Trace spans.", exception);
        }
    }

    private static bool Matches(TraceContext left, TraceContext right) =>
        left.ServiceId == right.ServiceId &&
        left.ResourcePayload.AsSpan().SequenceEqual(right.ResourcePayload) &&
        left.ScopePayload.AsSpan().SequenceEqual(right.ScopePayload) &&
        left.ResourceSchemaUrl == right.ResourceSchemaUrl && left.ScopeSchemaUrl == right.ScopeSchemaUrl;

    private static bool ValidId(ByteString value, int length, bool optional) =>
        optional && value.Length == 0 || value.Length == length && value.Span.IndexOfAnyExcept((byte)0) >= 0;

    internal static bool TryTime(ulong nanos, out DateTimeOffset value)
    {
        ulong ticks = nanos / 100;
        if (ticks > (ulong)(DateTimeOffset.MaxValue.Ticks - DateTimeOffset.UnixEpoch.Ticks)) { value = default; return false; }
        value = DateTimeOffset.UnixEpoch.AddTicks((long)ticks);
        return true;
    }
}
