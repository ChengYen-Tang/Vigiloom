using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class DeviceDeletion(IDbContextFactory<ResourcesDbContext> contexts, ResourceWork events, TimeProvider clock)
{
    public async Task<DeviceResultStatus> DeleteAsync(Guid id, string? version, Guid actor, CancellationToken token)
    {
        if (actor == Guid.Empty) throw new ArgumentException("An authenticated actor is required.", nameof(actor));
        if (!DeviceManagement.TryVersion(version, out byte[] expected)) return DeviceResultStatus.Invalid;

        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        if (!await PublicationMutationLock.TryAcquireAsync(db, token)) return DeviceResultStatus.Conflict;
        Device? device = await db.Devices.FromSqlInterpolated(
            $"SELECT * FROM resources.Devices WITH (XLOCK,HOLDLOCK) WHERE Id={id}").SingleOrDefaultAsync(token);
        if (device is null) return DeviceResultStatus.NotFound;
        if (!device.Version.AsSpan().SequenceEqual(expected)) return DeviceResultStatus.Conflict;

        Guid[] agents = await db.Agents.Where(a => a.DeviceId == id).Select(a => a.Id).ToArrayAsync(token);
        DateTimeOffset now = clock.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM resources.DeploymentLinks WHERE DeviceId={id};
            UPDATE g SET UpdatedAt={now} FROM resources.Groups g
                JOIN resources.DeviceGroups m ON m.GroupId=g.Id WHERE m.DeviceId={id};
            DELETE FROM resources.DeviceGroups WHERE DeviceId={id};
            DELETE FROM resources.DeviceTargets WHERE DeviceId={id};
            DELETE FROM resources.AgentEnrollments WHERE DeviceId={id};
            DELETE t FROM resources.AgentUpdateTargets t JOIN resources.Agents a ON a.Id=t.AgentId WHERE a.DeviceId={id};
            DELETE v FROM resources.AgentVersionAssignments v JOIN resources.Agents a ON a.Id=v.AgentId WHERE a.DeviceId={id};
            DELETE FROM resources.Agents WHERE DeviceId={id};
            """, token);
        db.Devices.Remove(device);
        db.DeviceAudits.Add(new DeviceAudit(id, actor, "deleted", now));
        await db.SaveChangesAsync(token);
        // Old registrations accumulate on reinstallation. Keep each cleanup message within the outbox limit.
        foreach (Guid[] batch in agents.Chunk(128).DefaultIfEmpty(Array.Empty<Guid>()))
            await events.PublishAsync(db, new DeviceDeleted(id, batch), token);
        await transaction.CommitAsync(token);
        return DeviceResultStatus.Success;
    }
}
