using Vigiloom.Contracts.Agent;
using Vigiloom.UpdateSecurity;
using Vigiloom.Updater.Core.Packages;

namespace Vigiloom.Updater.Core.Updates;

public sealed record UpdateRequestResult(CurrentAssignmentStatus Assignment, UpdateState? State = null);

/// <summary>Resolves a local request, acquires its publisher-signed package and performs the update.</summary>
/// <remarks>All settings are installer-owned. Requests are processed sequentially after recovery.</remarks>
public sealed class UpdateRequestProcessor(CentralAssignmentClient central, CentralPackageAcquirer packages,
    UpdateTransaction transaction, UpdateJournal journal, IAgentUpdateRuntime runtime, Uri server, Guid deviceId,
    string installationRoot, string runtimeIdentifier, string updaterVersion, UpdateResultDelivery? delivery = null,
    Func<string, CancellationToken, Task>? retainCredential = null, TimeProvider? clock = null)
{
    public async Task<UpdateRequestResult> ProcessAsync(UpdateHandoff request, CancellationToken token)
    {
        CurrentAssignment assignment = await central.GetAsync(server, deviceId, request, token);
        if (assignment.Status is CurrentAssignmentStatus.Available or CurrentAssignmentStatus.Changed && retainCredential is not null)
            await retainCredential(request.Credential, token);
        if (assignment.Status is CurrentAssignmentStatus.Available or CurrentAssignmentStatus.Changed && delivery is not null)
            await delivery.FlushAsync(server, request.Credential, token);
        if (assignment is not { Status: CurrentAssignmentStatus.Available, Target: not null })
            return new(assignment.Status);

        await journal.PruneAcknowledgedAsync(assignment.Target.UpdateId, token);
        UpdateState? existing = await journal.ReadAsync(token);
        if (existing?.Id == request.UpdateId && existing.Phase is UpdatePhase.Succeeded or UpdatePhase.RollbackFailed or UpdatePhase.Failed or UpdatePhase.RolledBack)
            return new(CurrentAssignmentStatus.Available, existing);
        if (existing is not null && existing.Phase is not (UpdatePhase.Succeeded or UpdatePhase.RolledBack or UpdatePhase.Failed))
            throw new InvalidOperationException("The previous update must be recovered first.");

        AgentVersionTarget target = assignment.Target;
        UpdateProvenance provenance = new(Guid.ParseExact(request.Credential.AsSpan(4, 36), "D"), target.PackageId, target.ManifestSha256, target.PackageVersion);
        try
        {
            if (!AgentPlatform.CanRun(runtimeIdentifier, AgentPlatform.Detect(), target.RuntimeIdentifier))
                throw new InvalidDataException("The assigned package targets a different platform.");
            string previous = await runtime.GetSelectedDirectoryAsync(token);
            string? currentVersion = ReadCurrentVersion(previous, existing);
            await using AcquiredPackage package = await packages.AcquireAsync(target.ManifestSha256, target.PackageVersion, target.RuntimeIdentifier,
                request.Credential, token);
            using CancellationTokenSource stopProgress = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task progress = delivery is null ? Task.CompletedTask : ReportProgressAsync(request.Credential, stopProgress.Token);
            UpdateState result;
            try
            {
                result = await transaction.ApplyAsync(server, request.Credential, target, package.Manifest, package.Archive,
                    installationRoot, previous, target.RuntimeIdentifier, updaterVersion, currentVersion, token, provenance);
            }
            finally
            {
                await stopProgress.CancelAsync();
                await progress;
            }
            if (delivery is not null) await delivery.FlushAsync(server, request.Credential, token);
            return new(CurrentAssignmentStatus.Available, result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            UpdateState? state = await journal.ReadAsync(token);
            if (state?.Id != target.UpdateId)
                await journal.RecordPreparationFailureAsync(target.UpdateId, provenance, (clock ?? TimeProvider.System).GetUtcNow(), token);
            throw;
        }
    }

    internal static string? ReadCurrentVersion(string selectedDirectory, UpdateState? existing)
    {
        try { return InstalledAgentVersion.Read(selectedDirectory); }
        catch (Exception error) when (existing?.Phase == UpdatePhase.Failed &&
            error is IOException or UnauthorizedAccessException or InvalidDataException or BadImageFormatException)
        {
            StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string selected = Path.GetFullPath(selectedDirectory);
            if (string.Equals(Path.GetFullPath(existing.TargetDirectory), selected, comparison))
                return existing.Provenance?.PackageVersion;
            if (string.Equals(Path.GetFullPath(existing.PreviousDirectory), selected, comparison))
                return existing.PreviousAgentVersion;
            throw;
        }
    }

    private async Task ReportProgressAsync(string credential, CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try { await delivery!.ReportProgressAsync(server, credential, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { /* A progress observation never blocks the local update. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
