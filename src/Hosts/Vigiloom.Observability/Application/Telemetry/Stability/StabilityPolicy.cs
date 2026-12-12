using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Telemetry.Retention;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry.Stability;

internal sealed class StabilityPolicy(IDbContextFactory<ServiceObservabilityDbContext> contexts, StabilityOptions defaults)
{
    internal static async Task<StabilityOptions> CurrentAsync(ServiceObservabilityDbContext db, StabilityOptions defaults,
        CancellationToken token) => Resolve(defaults, await db.TelemetryRetentionSettings.AsNoTracking().Where(x => x.Slot == 1)
            .Select(x => x.StabilitySettingsJson).SingleOrDefaultAsync(token));

    internal async Task<StabilitySettingsView> ReadAsync(CancellationToken token)
    {
        await TelemetryRetentionSettings.EnsureAsync(contexts, token);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        TelemetryRetentionSetting row = await db.TelemetryRetentionSettings.AsNoTracking().SingleAsync(x => x.Slot == 1, token);
        return new(Resolve(defaults, row.StabilitySettingsJson).ToSettings(), Convert.ToBase64String(row.Version));
    }

    internal async Task<bool> SaveAsync(StabilitySettingsView input, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input.Settings);
        StabilityOptions options = defaults.WithSettings(input.Settings);
        if (!options.IsValid()) throw new ArgumentException("Invalid stability settings.");
        await TelemetryRetentionSettings.EnsureAsync(contexts, token);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        TelemetryRetentionSetting row = await db.TelemetryRetentionSettings
            .FromSqlRaw("SELECT * FROM [service].[TelemetryRetentionSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1")
            .SingleAsync(token);
        if (input.Version != Convert.ToBase64String(row.Version)) return false;
        row.StabilitySettingsJson = JsonSerializer.Serialize(options.ToSettings());
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }

    internal static StabilityOptions Resolve(StabilityOptions defaults, string? json) => json is null ? defaults :
        defaults.WithSettings(JsonSerializer.Deserialize<StabilitySettings>(json)
            ?? throw new InvalidOperationException("Invalid saved stability settings."));
}
