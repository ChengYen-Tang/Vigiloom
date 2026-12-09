using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Devices;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using static Vigiloom.Resources.Application.AgentIdentity.AgentCredentials;

using Vigiloom.Resources.Application;

namespace Vigiloom.Resources.Application.AgentIdentity;

/// <summary>Owns device-bound Agent registration and credentials.</summary>
public sealed class AgentRegistration(IDbContextFactory<ResourcesDbContext> contexts, TimeProvider clock, ResourceWork outbox)
{
    public async Task<AgentInstallationResponse?> InstallAsync(string? name, string? address, Guid actorId, Guid installationId, byte[]? secret, CancellationToken token)
    {
        name = name?.Trim();
        if (actorId == Guid.Empty || installationId.Version != 7 || secret is not { Length: 32 } || name is null || name.Length is 0 or > 256 || !TargetAddress.TryNormalize(address, out string? normalized)) return null;
        DateTimeOffset now = clock.GetUtcNow();
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        AgentEnrollment? existing = await db.AgentEnrollments.AsNoTracking().SingleOrDefaultAsync(item => item.Id == installationId, token);
        if (existing is not null)
            return existing.RevokedAt is null && existing.ExpiresAt > now && CryptographicOperations.FixedTimeEquals(existing.Verifier, SHA256.HashData(secret))
                ? new AgentInstallationResponse(existing.DeviceId, Encode("vle", existing.Id, secret)) : null;
            Device device = new(name, normalized, true, now);
            AgentEnrollment enrollment = new()
            { Id = installationId, DeviceId = device.Id, DeviceGeneration = device.AgentAuthorizationGeneration,
                Verifier = SHA256.HashData(secret), CreatedAt = now, ExpiresAt = now.AddMinutes(15) };
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            db.Devices.Add(device);
            db.DeviceAudits.Add(new DeviceAudit(device.Id, actorId, "created", now));
            db.AgentEnrollments.Add(enrollment);
            await db.SaveChangesAsync(token);
            await outbox.PublishAsync(db, new NetworkDeviceChanged(device.Id, device.Version), token);
            await outbox.PublishAsync(db, new AgentDeviceChanged(device.Id, device.Version), token);
            await outbox.PublishAsync(db, new AgentRegistrationAudit(device.Id, null, actorId, "EnrollmentIssued", now), token);
            await transaction.CommitAsync(token);
            return new AgentInstallationResponse(device.Id, Encode("vle", enrollment.Id, secret));
    }

    public async Task<Guid[]> ActiveAsync(IReadOnlyList<Guid> agentIds, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await ActiveRegistrations(db).Where(agent => agentIds.Contains(agent.Id))
            .Select(agent => agent.Id).ToArrayAsync(token);
    }

    public async Task<IReadOnlyList<DeviceAgentOverview>> OverviewAsync(IReadOnlyList<Guid> deviceIds, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        DeviceAgentState[] devices = await db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.Id))
            .Select(d => new DeviceAgentState(d.Id, d.AgentAuthorizationGeneration, d.DeepMonitoring && d.IsEnabled && !d.IsArchived)).ToArrayAsync(token);
        var agents = await db.Agents.AsNoTracking().Where(a => deviceIds.Contains(a.DeviceId) && a.RevokedAt == null)
            .Select(a => new { a.DeviceId, Summary = new AgentRegistrationSummary(a.Id, a.DeviceGeneration, a.CreatedAt, a.RevokedAt) }).ToArrayAsync(token);
        var byDevice = agents.ToLookup(a => a.DeviceId);
        return devices.Select(device => new DeviceAgentOverview(device,
            byDevice[device.DeviceId].Select(x => x.Summary).SingleOrDefault(x => x.DeviceGeneration == device.Generation))).ToArray();
    }

    public async Task<DeviceAgentRegistrations?> ListAsync(Guid deviceId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        long? generation = await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => (long?)d.AgentAuthorizationGeneration).SingleOrDefaultAsync(token);
        if (generation is null) return null;
        AgentRegistrationSummary[] agents = await db.Agents.AsNoTracking().Where(a => a.DeviceId == deviceId).OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.RowId)
            .Take(50).Select(a => new AgentRegistrationSummary(a.Id, a.DeviceGeneration, a.CreatedAt, a.RevokedAt)).ToArrayAsync(token);
        AgentEnrollmentSummary[] enrollments = await db.AgentEnrollments.AsNoTracking().Where(e => e.DeviceId == deviceId).OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.RowId)
            .Take(50).Select(e => new AgentEnrollmentSummary(e.Id, e.DeviceGeneration, e.CreatedAt, e.ExpiresAt, e.RevokedAt, e.AgentId != null)).ToArrayAsync(token);
        return new(agents, enrollments, generation.Value);
    }

    public async Task<DeviceAgentOwnership?> GetOwnershipAsync(Guid deviceId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        DeviceAgentState? device = await db.Devices.AsNoTracking().Where(x => x.Id == deviceId)
            .Select(x => new DeviceAgentState(x.Id, x.AgentAuthorizationGeneration, x.DeepMonitoring && x.IsEnabled && !x.IsArchived))
            .SingleOrDefaultAsync(token);
        if (device is null) return null;
        AgentRegistrationSummary? agent = await db.Agents.AsNoTracking().Where(x => x.DeviceId == deviceId && x.DeviceGeneration == device.Generation)
            .OrderBy(x => x.RevokedAt != null).ThenByDescending(x => x.CreatedAt).ThenByDescending(x => x.RowId)
            .Select(x => new AgentRegistrationSummary(x.Id, x.DeviceGeneration, x.CreatedAt, x.RevokedAt)).FirstOrDefaultAsync(token);
        return new(device, agent);
    }

    public async Task<AgentEnrollmentIssue> IssueAsync(Guid deviceId, Guid actorId, CancellationToken token)
    {
        if (actorId == Guid.Empty) return new(AgentRegistrationStatus.Invalid);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        Device? device = await LockDeviceAsync(db, deviceId, token);
        if (device is null) return new(AgentRegistrationStatus.NotFound);
        if (!Eligible(device)) return new(AgentRegistrationStatus.Conflict);
        DateTimeOffset now = clock.GetUtcNow();
        RegisteredAgent? active = await db.Agents.SingleOrDefaultAsync(a => a.DeviceId == deviceId && a.RevokedAt == null, token);
        if (active is not null && active.DeviceGeneration == device.AgentAuthorizationGeneration) return new(AgentRegistrationStatus.Conflict);
        active?.RevokedAt = now;
        AgentEnrollment[] old = await db.AgentEnrollments.Where(e => e.DeviceId == deviceId && e.RevokedAt == null).ToArrayAsync(token);
        foreach (AgentEnrollment? enrollment in old) enrollment.RevokedAt = now;
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        try
        {
            AgentEnrollment enrollment = new()
            { Id = Guid.CreateVersion7(), DeviceId = deviceId, DeviceGeneration = device.AgentAuthorizationGeneration,
                Verifier = SHA256.HashData(secret), CreatedAt = now, ExpiresAt = now.AddMinutes(15) };
            db.AgentEnrollments.Add(enrollment);
            await db.SaveChangesAsync(token);

            if (active is not null) await outbox.PublishAsync(db, new AgentRegistrationChanged(active.Id, deviceId, true), token);
            await outbox.PublishAsync(db, new AgentRegistrationAudit(deviceId, active?.Id, actorId, "EnrollmentIssued", now), token);
            await db.Database.CurrentTransaction!.CommitAsync(token);
            return new(AgentRegistrationStatus.Success, Encode("vle", enrollment.Id, secret), enrollment.ExpiresAt);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<AgentEnrollmentResult> RedeemAsync(string? value, byte[]? verifier, CancellationToken token)
    {
        if (!TryDecode(value, "vle", out Guid id, out byte[]? secret)) return new(AgentRegistrationStatus.Invalid);
        try
        {
            if (verifier is not { Length: 32 }) return new(AgentRegistrationStatus.Invalid);
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            Guid? binding = await db.AgentEnrollments.AsNoTracking().Where(e => e.Id == id).Select(e => (Guid?)e.DeviceId).SingleOrDefaultAsync(token);
            if (binding is null) return new(AgentRegistrationStatus.Invalid);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            Device? device = await LockDeviceAsync(db, binding.Value, token);
            AgentEnrollment? enrollment = await db.AgentEnrollments.SingleOrDefaultAsync(e => e.Id == id, token);
            DateTimeOffset now = clock.GetUtcNow();
            if (device is null || !Eligible(device) || enrollment is null || enrollment.RevokedAt is not null || enrollment.ExpiresAt <= now ||
                enrollment.DeviceGeneration != device.AgentAuthorizationGeneration || !CryptographicOperations.FixedTimeEquals(enrollment.Verifier, SHA256.HashData(secret)))
                return new(AgentRegistrationStatus.Invalid);
            if (enrollment.AgentId is { } existingId)
            {
                RegisteredAgent? existing = await db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == existingId, token);
                return existing is not null && existing.RevokedAt is null && CryptographicOperations.FixedTimeEquals(existing.Verifier, verifier)
                    ? new(AgentRegistrationStatus.Success, existing.Id) : new(AgentRegistrationStatus.Invalid);
            }
            if (await db.Agents.AnyAsync(a => a.DeviceId == device.Id && a.RevokedAt == null, token)) return new(AgentRegistrationStatus.Conflict);
            RegisteredAgent agent = new()
            { Id = Guid.CreateVersion7(), DeviceId = device.Id, DeviceGeneration = enrollment.DeviceGeneration,
                Verifier = verifier.ToArray(), CreatedAt = now };
            db.Agents.Add(agent);
            enrollment.AgentId = agent.Id;
            await db.SaveChangesAsync(token);

            await outbox.PublishAsync(db, new AgentRegistrationChanged(agent.Id, device.Id, false), token);
            await outbox.PublishAsync(db, new AgentRegistrationAudit(device.Id, agent.Id, null, "AgentEnrolled", now), token);
            await db.Database.CurrentTransaction!.CommitAsync(token);
            return new(AgentRegistrationStatus.Success, agent.Id);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<RegisteredAgentIdentity?> AuthenticateAsync(string? credential, CancellationToken token)
    {
        if (!TryDecode(credential, "vla", out Guid id, out byte[]? secret)) return null;
        try
        {
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            AgentVerifier? agent = await ActiveRegistrations(db).Where(agent => agent.Id == id)
                .Select(agent => new AgentVerifier(agent.DeviceId, agent.DeviceGeneration, agent.Verifier)).SingleOrDefaultAsync(token);
            return agent is not null && CryptographicOperations.FixedTimeEquals(agent.Verifier, SHA256.HashData(secret))
                ? new(id, agent.DeviceId, agent.Generation) : null;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<AgentEnrollmentResult> RecoverAsync(string? enrollmentSecret, string? machineProof, CancellationToken token)
    {
        if (!TryDecode(enrollmentSecret, "vle", out Guid enrollmentId, out byte[]? enrollmentBytes)) return new(AgentRegistrationStatus.Invalid);
        try
        {
            if (!TryDecode(machineProof, "vlr", out Guid proofId, out byte[]? machineBytes)) return new(AgentRegistrationStatus.Invalid);
            try
            {
                if (enrollmentId != proofId) return new(AgentRegistrationStatus.Invalid);
                await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
                AgentEnrollment? enrollment = await db.AgentEnrollments.AsNoTracking().SingleOrDefaultAsync(e => e.Id == enrollmentId, token);
                if (enrollment is null || enrollment.RevokedAt is not null || enrollment.AgentId is null ||
                    !CryptographicOperations.FixedTimeEquals(enrollment.Verifier, SHA256.HashData(enrollmentBytes))) return new(AgentRegistrationStatus.Invalid);
                RegisteredAgent? agent = await db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == enrollment.AgentId, token);
                if (agent is null || agent.RevokedAt is not null || !CryptographicOperations.FixedTimeEquals(agent.Verifier, SHA256.HashData(machineBytes)))
                    return new(AgentRegistrationStatus.Invalid);
                Device? device = await db.Devices.AsNoTracking().SingleOrDefaultAsync(d => d.Id == agent.DeviceId, token);
                return device is not null && Eligible(device) && device.AgentAuthorizationGeneration == agent.DeviceGeneration
                    ? new(AgentRegistrationStatus.Success, agent.Id) : new(AgentRegistrationStatus.Invalid);
            }
            finally { CryptographicOperations.ZeroMemory(machineBytes); }
        }
        finally { CryptographicOperations.ZeroMemory(enrollmentBytes); }
    }

    public async Task<AgentRegistrationStatus> BeginRotationAsync(string? credential, byte[]? verifier, CancellationToken token)
    {
        if (!TryDecode(credential, "vla", out Guid id, out byte[]? secret)) return AgentRegistrationStatus.Invalid;
        try
        {
            if (verifier is not { Length: 32 }) return AgentRegistrationStatus.Invalid;
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            Guid? binding = await db.Agents.AsNoTracking().Where(a => a.Id == id).Select(a => (Guid?)a.DeviceId).SingleOrDefaultAsync(token);
            if (binding is null) return AgentRegistrationStatus.Invalid;
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            Device? device = await LockDeviceAsync(db, binding.Value, token);
            RegisteredAgent? agent = await db.Agents.SingleAsync(a => a.Id == id, token);
            if (device is null || !Eligible(device) || agent.RevokedAt is not null || agent.DeviceGeneration != device.AgentAuthorizationGeneration ||
                !CryptographicOperations.FixedTimeEquals(agent.Verifier, SHA256.HashData(secret)) || CryptographicOperations.FixedTimeEquals(agent.Verifier, verifier))
                return AgentRegistrationStatus.Invalid;
            DateTimeOffset now = clock.GetUtcNow();
            if (agent.PendingVerifier is not null && agent.PendingUntil > now)
                return CryptographicOperations.FixedTimeEquals(agent.PendingVerifier, verifier) ? AgentRegistrationStatus.Success : AgentRegistrationStatus.Conflict;
            agent.PendingVerifier = verifier.ToArray();
            agent.PendingUntil = now.AddMinutes(15);
            await db.SaveChangesAsync(token);

            await outbox.PublishAsync(db, new AgentRegistrationAudit(device.Id, agent.Id, null, "RotationStarted", now), token);
            await db.Database.CurrentTransaction!.CommitAsync(token);
            return AgentRegistrationStatus.Success;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<AgentRegistrationStatus> FinishRotationAsync(string? credential, CancellationToken token)
    {
        if (!TryDecode(credential, "vla", out Guid id, out byte[]? secret)) return AgentRegistrationStatus.Invalid;
        try
        {
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            Guid? binding = await db.Agents.AsNoTracking().Where(a => a.Id == id).Select(a => (Guid?)a.DeviceId).SingleOrDefaultAsync(token);
            if (binding is null) return AgentRegistrationStatus.Invalid;
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            Device? device = await LockDeviceAsync(db, binding.Value, token);
            RegisteredAgent? agent = await db.Agents.SingleAsync(a => a.Id == id, token);
            if (device is null || !Eligible(device) || agent.RevokedAt is not null || agent.DeviceGeneration != device.AgentAuthorizationGeneration)
                return AgentRegistrationStatus.Invalid;
            byte[]? digest = SHA256.HashData(secret);
            if (agent.PendingVerifier is null && CryptographicOperations.FixedTimeEquals(agent.Verifier, digest)) return AgentRegistrationStatus.Success;
            DateTimeOffset now = clock.GetUtcNow();
            if (agent.PendingVerifier is null || agent.PendingUntil <= now || !CryptographicOperations.FixedTimeEquals(agent.PendingVerifier, digest))
                return AgentRegistrationStatus.Invalid;
            agent.Verifier = agent.PendingVerifier;
            agent.PendingVerifier = null;
            agent.PendingUntil = null;
            await db.SaveChangesAsync(token);

            await outbox.PublishAsync(db, new AgentRegistrationAudit(device.Id, agent.Id, null, "RotationFinished", now), token);
            await db.Database.CurrentTransaction!.CommitAsync(token);
            return AgentRegistrationStatus.Success;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<AgentRegistrationStatus> RevokeEnrollmentAsync(Guid enrollmentId, Guid actorId, CancellationToken token)
    {
        if (actorId == Guid.Empty) return AgentRegistrationStatus.Invalid;
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        Guid? deviceId = await db.AgentEnrollments.AsNoTracking().Where(e => e.Id == enrollmentId).Select(e => (Guid?)e.DeviceId).SingleOrDefaultAsync(token);
        if (deviceId is null) return AgentRegistrationStatus.NotFound;
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await LockDeviceAsync(db, deviceId.Value, token);
        AgentEnrollment? enrollment = await db.AgentEnrollments.SingleAsync(e => e.Id == enrollmentId, token);
        if (enrollment.RevokedAt is not null) return AgentRegistrationStatus.Success;
        DateTimeOffset now = clock.GetUtcNow();
        enrollment.RevokedAt = now;
        await db.SaveChangesAsync(token);

        await outbox.PublishAsync(db, new AgentRegistrationAudit(enrollment.DeviceId, enrollment.AgentId, actorId, "EnrollmentRevoked", now), token);
        await db.Database.CurrentTransaction!.CommitAsync(token);
        return AgentRegistrationStatus.Success;
    }

    public async Task<AgentRegistrationStatus> RevokeAsync(Guid agentId, Guid actorId, CancellationToken token)
    {
        if (actorId == Guid.Empty) return AgentRegistrationStatus.Invalid;
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        Guid? deviceId = await db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => (Guid?)a.DeviceId).SingleOrDefaultAsync(token);
        if (deviceId is null) return AgentRegistrationStatus.NotFound;
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await LockDeviceAsync(db, deviceId.Value, token);
        RegisteredAgent? agent = await db.Agents.SingleAsync(a => a.Id == agentId, token);
        if (agent.RevokedAt is not null) return AgentRegistrationStatus.Success;
        DateTimeOffset now = clock.GetUtcNow();
        agent.RevokedAt = now;
        await db.SaveChangesAsync(token);

        await outbox.PublishAsync(db, new AgentRegistrationChanged(agent.Id, agent.DeviceId, true), token);
        await outbox.PublishAsync(db, new AgentRegistrationAudit(agent.DeviceId, agent.Id, actorId, "AgentRevoked", now), token);
        await db.Database.CurrentTransaction!.CommitAsync(token);
        return AgentRegistrationStatus.Success;
    }

    private static Task<Device?> LockDeviceAsync(ResourcesDbContext db, Guid id, CancellationToken token) =>
        db.Devices.FromSql($"SELECT * FROM [resources].[Devices] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}").SingleOrDefaultAsync(token);

    private static IQueryable<RegisteredAgent> ActiveRegistrations(ResourcesDbContext db) =>
        from agent in db.Agents.AsNoTracking()
        join device in db.Devices.AsNoTracking() on agent.DeviceId equals device.Id
        where agent.RevokedAt == null && agent.DeviceGeneration == device.AgentAuthorizationGeneration &&
            device.DeepMonitoring && device.IsEnabled && !device.IsArchived
        select agent;

    private static bool Eligible(Device device) => !device.IsArchived && device.IsEnabled && device.DeepMonitoring;

    private sealed record AgentVerifier(Guid DeviceId, long Generation, byte[] Verifier);
}
