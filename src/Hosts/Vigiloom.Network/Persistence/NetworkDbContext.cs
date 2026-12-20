using Microsoft.EntityFrameworkCore;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Domain.SpeedTests;

namespace Vigiloom.Network.Persistence;

public sealed class NetworkDbContext(DbContextOptions<NetworkDbContext> options) : DbContext(options)
{
    public DbSet<SpeedSetting> SpeedSettings => Set<SpeedSetting>();
    public DbSet<SpeedRun> SpeedRuns => Set<SpeedRun>();
    public DbSet<PingSample> PingSamples => Set<PingSample>();
    public DbSet<PingRollup> PingRollups => Set<PingRollup>();
    public DbSet<PingSetting> PingSettings => Set<PingSetting>();
    public DbSet<PingTargetState> PingTargets => Set<PingTargetState>();
    public DbSet<PingStateEvent> PingStateEvents => Set<PingStateEvent>();
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("network");
        modelBuilder.Entity<DeletedPingDevice>(deleted =>
        {
            deleted.ToTable("DeletedPingDevices");
            deleted.HasKey(row => row.DeviceId);
            deleted.Property(row => row.DeviceId).ValueGeneratedNever();
        });
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<SpeedSetting> speedSettings = modelBuilder.Entity<SpeedSetting>();
        speedSettings.ToTable("SpeedSettings", t =>
        {
            t.HasCheckConstraint("CK_SpeedSettings_Id", "[Id] <> '00000000-0000-0000-0000-000000000000'");
            t.HasCheckConstraint("CK_SpeedSettings_RetentionDays", "[RetentionDays] BETWEEN 1 AND 3650");
        });
        speedSettings.HasKey(x => x.Id).IsClustered(false);
        speedSettings.Property(x => x.Id).ValueGeneratedNever();
        speedSettings.Property(x => x.RowId).UseIdentityColumn();
        speedSettings.HasIndex(x => x.RowId).IsUnique().IsClustered();
        speedSettings.Property(x => x.Name).HasMaxLength(32);
        speedSettings.Property(x => x.RetentionDays).HasDefaultValue(365);
        speedSettings.HasIndex(x => x.Name).IsUnique();
        speedSettings.Property(x => x.Version).IsRowVersion();
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<SpeedRun> run = modelBuilder.Entity<SpeedRun>();
        run.ToTable("SpeedRuns", t => t.HasCheckConstraint("CK_SpeedRuns_Id", "[Id] <> '00000000-0000-0000-0000-000000000000'"));
        run.HasKey(x => x.Id).IsClustered(false);
        run.Property(x => x.Id).ValueGeneratedNever();
        run.Property(x => x.RowId).UseIdentityColumn();
        run.HasIndex(x => x.RowId).IsUnique().IsClustered();
        run.Property(x => x.Location).HasMaxLength(32);
        run.Property(x => x.Provider).HasMaxLength(100);
        run.Property(x => x.Server).HasMaxLength(253);
        run.Property(x => x.City).HasMaxLength(100);
        run.Property(x => x.Country).HasMaxLength(100);
        run.Property(x => x.Isp).HasMaxLength(256);
        run.Property(x => x.DiagnosticCode).HasMaxLength(64);
        run.Property(x => x.Version).IsRowVersion();
        run.HasIndex(x => x.Location).IsUnique().HasFilter("[State] < 2");
        run.HasIndex(x => new { x.RequestedBy, x.RequestId }).IsUnique().HasFilter(null);
        run.HasIndex(x => new { x.RequestedAt, x.RowId });
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingSample> sample = modelBuilder.Entity<PingSample>();
        sample.Property(x => x.AdapterId).HasMaxLength(256).UseCollation("Latin1_General_100_BIN2");
        sample.ToTable("PingSamples");
        sample.HasKey(x => x.RowId).IsClustered();
        sample.Property(x => x.RowId).UseIdentityColumn();
        sample.Property(x => x.Location).HasMaxLength(256).IsRequired();
        sample.HasIndex(x => new { x.DeviceId, x.OccurredAt, x.RowId });
        sample.HasIndex(x => new { x.OccurredAt, x.RowId });
        sample.Property(x => x.Target).HasMaxLength(253);
        sample.Property(x => x.ResolvedAddress).HasMaxLength(64);
        sample.HasIndex(x => new { x.DeviceId, x.Target, x.Generation }).IsUnique().HasFilter("[Generation] IS NOT NULL AND [Target] IS NOT NULL");
        sample.HasIndex(x => x.RowId).HasFilter("[Aggregated] = 0").HasDatabaseName("IX_PingSamples_Unaggregated");

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingRollup> rollup = modelBuilder.Entity<PingRollup>();
        rollup.Property(x => x.AdapterId).HasMaxLength(256).UseCollation("Latin1_General_100_BIN2");
        rollup.ToTable("PingRollups");
        rollup.HasKey(x => x.RowId).IsClustered();
        rollup.Property(x => x.RowId).UseIdentityColumn();
        rollup.Property(x => x.Target).HasMaxLength(253);
        rollup.Property(x => x.Location).HasMaxLength(256).IsRequired();
        rollup.HasIndex(x => new { x.DeviceId, x.WindowStart, x.Target, x.Location, x.AdapterId })
            .HasDatabaseName("IX_PingRollups_DeviceId_WindowStart_Target_Location").IsUnique().HasFilter(null);
        rollup.HasIndex(x => new { x.WindowStart, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingSetting> setting = modelBuilder.Entity<PingSetting>();
        setting.ToTable("PingSettings", t =>
        {
            t.HasCheckConstraint("CK_PingSettings_Id", "[Id] <> '00000000-0000-0000-0000-000000000000'");
            t.HasCheckConstraint("CK_PingSettings_Retention", "[RawRetentionDays] BETWEEN 1 AND 3650 AND [RollupRetentionDays] BETWEEN 1 AND 3650");
        });
        setting.HasKey(x => x.Id).IsClustered(false);
        setting.Property(x => x.Id).ValueGeneratedNever();
        setting.Property(x => x.RowId).UseIdentityColumn();
        setting.HasIndex(x => x.RowId).IsUnique().IsClustered();
        setting.Property(x => x.Name).HasMaxLength(32);
        setting.Property(x => x.RawRetentionDays).HasDefaultValue(30);
        setting.Property(x => x.RollupRetentionDays).HasDefaultValue(365);
        setting.HasIndex(x => x.Name).IsUnique();
        setting.Property(x => x.Version).IsRowVersion();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingTargetState> state = modelBuilder.Entity<PingTargetState>();
        state.Property(x => x.AdapterId).HasMaxLength(256).UseCollation("Latin1_General_100_BIN2");
        state.ToTable("PingTargets");
        state.HasKey(x => new { x.DeviceId, x.Target }).IsClustered();
        state.Property(x => x.Target).HasMaxLength(253);
        state.Property(x => x.DeviceVersion).HasMaxLength(8).IsRequired();
        state.Property(x => x.Generation).IsConcurrencyToken();
        state.Property(x => x.LastTransitionGeneration).IsConcurrencyToken();
        state.Property(x => x.Location).HasMaxLength(256);
        state.Property(x => x.ResolvedAddress).HasMaxLength(64);
        state.HasIndex(x => new { x.Enabled, x.DueAt });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingStateEvent> change = modelBuilder.Entity<PingStateEvent>();
        change.ToTable("PingStateEvents");
        change.HasKey(x => x.RowId).IsClustered();
        change.Property(x => x.RowId).UseIdentityColumn();
        change.Property(x => x.Target).HasMaxLength(253);
        change.HasIndex(x => new { x.DeviceId, x.OccurredAt, x.RowId });
        change.HasIndex(x => new { x.DeviceId, x.Target, x.Generation }).IsUnique();
    }
}
