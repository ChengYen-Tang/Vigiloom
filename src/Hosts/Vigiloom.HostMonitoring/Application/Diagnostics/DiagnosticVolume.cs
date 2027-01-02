using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.HostMonitoring.Domain.Diagnostics;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.Diagnostics;

public sealed class DiagnosticVolume(IConfiguration configuration, IDbContextFactory<HostMonitoringDbContext> contexts,
    TimeProvider clock)
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, MaxDepth = 10
    };

    private readonly long capacity = configuration.GetValue("Vigiloom:Diagnostics:CapacityBytes", 1L << 30);
    private readonly string root = Path.GetFullPath(configuration["Vigiloom:Diagnostics:Path"] ??
        Path.Combine(AppContext.BaseDirectory, "diagnostics"));

    internal string FilePath(Guid id) => Path.Combine(root, $"{id:N}.json.gz");

    internal async Task<bool> AllowsAsync(HostMonitoringDbContext db, Incident row, int size, DateTimeOffset now, CancellationToken token)
    {
        IQueryable<Incident> samples = db.Incidents.Where(i => i.StoredAt != null);
        if (!row.Manual)
        {
            DateTimeOffset day = new(now.UtcDateTime.Date);
            IQueryable<Incident> today = samples.Where(i => !i.Manual && i.StoredAt >= day);
            if (await today.AnyAsync(i => i.Fingerprint == row.Fingerprint, token) ||
                await today.CountAsync(i => i.DeviceId == row.DeviceId, token) >= 3) return false;
        }
        return capacity >= size && await samples.SumAsync(i => (long)i.PackageBytes, token) <= capacity - size;
    }

    // The file store is shared by all replicas. Only publication and garbage collection take this SQL lock.
    private static Task LockAsync(HostMonitoringDbContext db, CancellationToken token) =>
        db.Database.ExecuteSqlRawAsync("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = 'vigiloom.diagnostic.volume',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000;
            IF @result < 0 THROW 51000, 'Diagnostic volume busy.', 1;
            """, token);

    public async Task<bool> PublishAsync(RegisteredAgentIdentity identity, Guid id, byte[] gzip, CancellationToken token)
    {
        if (gzip.Length is 0 or > DiagnosticLimits.PackageBytes) return false;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        Incident? expected = await db.Incidents.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id &&
            i.AgentId == identity.AgentId && i.DeviceId == identity.DeviceId, token);
        if (expected is null) return false;
        if (expected.StoredAt is not null || expected.SummaryOnly) return true;
        byte[]? content = await ValidateAsync(gzip, expected, token);
        if (content is null) return false;

        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        if (!await AgentDeviceLock.AcquireReceiptForDeviceAsync(db, identity.AgentId, identity.DeviceId, token)) return false;
        await LockAsync(db, token);
        Incident? row = await db.Incidents.FindAsync([id], token);
        if (row is null || row.AgentId != identity.AgentId || row.DeviceId != identity.DeviceId ||
            row.FirstAt != expected.FirstAt) return false;
        if (row.StoredAt is not null || row.SummaryOnly) return true;
        DateTimeOffset now = clock.GetUtcNow();
        if (row.FirstAt <= now.AddDays(-DiagnosticLimits.RetentionDays) ||
            !await AllowsAsync(db, row, content.Length, now, token)) row.SummaryOnly = true;
        else
        {
            Directory.CreateDirectory(root);
            string path = FilePath(row.Id);
            string temp = path + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, content, token);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
            row.StoredAt = now;
            row.PackageBytes = content.Length;
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return true;
    }

    private static async Task<byte[]?> ValidateAsync(byte[] gzip, Incident row, CancellationToken token)
    {
        try
        {
            using MemoryStream source = new(gzip);
            await using GZipStream input = new(source, CompressionMode.Decompress);
            using MemoryStream plain = new();
            byte[] buffer = new byte[65536];
            int count;
            while ((count = await input.ReadAsync(buffer, token)) != 0)
            {
                if (plain.Length + count > DiagnosticLimits.ExpandedBytes) return null;
                plain.Write(buffer, 0, count);
            }
            DiagnosticSnapshot? snapshot = JsonSerializer.Deserialize<DiagnosticSnapshot>(
                plain.GetBuffer().AsSpan(0, (int)plain.Length), Strict);
            if (snapshot is null || !ReportValidation.Valid(snapshot, row.Id, row.FirstAt)) return null;
            // Publish only the validated fields. Do not store arbitrary gzip metadata or trailing bytes.
            using MemoryStream output = new();
            await using (GZipStream zip = new(output, CompressionLevel.Fastest, true))
                await JsonSerializer.SerializeAsync(zip, snapshot, cancellationToken: token);
            return output.Length <= DiagnosticLimits.PackageBytes ? output.ToArray() : null;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException) { return null; }
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset cutoff = clock.GetUtcNow().AddDays(-DiagnosticLimits.RetentionDays);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        await LockAsync(db, token);
        await db.Incidents.Where(i => i.FirstAt <= cutoff).ExecuteDeleteAsync(token);
        await db.Watchdogs.Where(s => s.ReceivedAt <= cutoff).ExecuteDeleteAsync(token);
        if (Directory.Exists(root))
        {
            HashSet<Guid> retained = await db.Incidents.Where(i => i.StoredAt != null).Select(i => i.Id).ToHashSetAsync(token);
            foreach (string path in Directory.EnumerateFiles(root, "*.json.gz*"))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (name.Length >= 32 && Guid.TryParseExact(name.AsSpan(0, 32), "N", out Guid id) &&
                    (name[32..] == ".json.gz.tmp" || name[32..] == ".json.gz" && !retained.Contains(id))) File.Delete(path);
            }
        }
        await tx.CommitAsync(token);
    }
}
