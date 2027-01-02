using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Domain.Diagnostics;
using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.HostMonitoring.Persistence;

/// <summary>Host-owned observations and receipts; Agent identity belongs to Resources.</summary>
public sealed class HostMonitoringDbContext(DbContextOptions<HostMonitoringDbContext> options) : DbContext(options)
{
    public const string MigrationHistory = "__EFMigrationsHistory_HostMonitoring";
    public DbSet<HostInboxState> InboxStates => Set<HostInboxState>();
    public DbSet<HostAgentStatus> AgentStatuses => Set<HostAgentStatus>();
    public DbSet<AgentReplayPolicy> ReplayPolicies => Set<AgentReplayPolicy>();
    public DbSet<AgentReplayGeneration> ReplayGenerations => Set<AgentReplayGeneration>();
    public DbSet<ReceivedBatch> ReceivedBatches => Set<ReceivedBatch>();
    public DbSet<HostLogMessageId> HostLogMessageIds => Set<HostLogMessageId>();
    public DbSet<HostSecurityBatch> HostSecurityBatches => Set<HostSecurityBatch>();
    public DbSet<AgentUpdateReceipt> UpdateReceipts => Set<AgentUpdateReceipt>();
    public DbSet<RuntimeObservation> RuntimeObservations => Set<RuntimeObservation>();
    public DbSet<VmInventory> VmInventories => Set<VmInventory>();
    public DbSet<HostMetric> HostMetrics => Set<HostMetric>();
    public DbSet<HostMetricRollup> HostMetricRollups => Set<HostMetricRollup>();

    internal DbSet<EsxiState> EsxiStates => Set<EsxiState>();
    internal DbSet<WatchdogState> Watchdogs => Set<WatchdogState>();
    internal DbSet<Incident> Incidents => Set<Incident>();
    internal DbSet<EsxiReading> EsxiReadings => Set<EsxiReading>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("agent");
        modelBuilder.Entity<WatchdogState>(state =>
        {
            state.ToTable("Watchdogs");
            state.HasKey(x => x.AgentId).IsClustered(false);
            state.Property(x => x.AgentId).ValueGeneratedNever();
            state.Property(x => x.RowId).UseIdentityColumn();
            state.HasIndex(x => x.RowId).IsUnique().IsClustered();
            state.HasIndex(x => x.DeviceId);
            state.Property(x => x.Version).HasMaxLength(80).IsUnicode(false);
            state.Property(x => x.SampleJson).HasMaxLength(4096).IsUnicode(false);
        });
        modelBuilder.Entity<Incident>(incident =>
        {
            incident.ToTable("DiagnosticIncidents");
            incident.HasKey(x => x.Id).IsClustered(false);
            incident.Property(x => x.Id).ValueGeneratedNever();
            incident.Property(x => x.RowId).UseIdentityColumn();
            incident.HasIndex(x => x.RowId).IsUnique().IsClustered();
            incident.HasIndex(x => new { x.DeviceId, x.FirstAt });
            incident.HasIndex(x => x.FirstAt);
            incident.Property(x => x.Fingerprint).HasMaxLength(64).IsUnicode(false);
            incident.HasIndex(x => x.StoredAt).HasFilter("[StoredAt] IS NOT NULL")
                .IncludeProperties(x => new { x.Fingerprint, x.DeviceId, x.PackageBytes, x.Manual });
        });
        modelBuilder.Entity<EsxiState>(state =>
        {
            state.ToTable("EsxiStates");
            state.HasKey(x => x.DeviceId).IsClustered();
            state.Property(x => x.DeviceId).ValueGeneratedNever();
        });
        modelBuilder.Entity<EsxiReading>(reading =>
        {
            reading.ToTable("EsxiReadings");
            reading.HasKey(x => x.RowId).IsClustered();
            reading.Property(x => x.RowId).UseIdentityColumn();
            reading.HasIndex(x => new { x.DeviceId, x.OccurredAt }).IsUnique();
            reading.HasIndex(x => x.OccurredAt);
            reading.HasOne<EsxiState>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<DeletedHostDevice>(device =>
        {
            device.ToTable("DeletedHostDevices");
            device.HasKey(x => x.DeviceId);
            device.Property(x => x.DeviceId).ValueGeneratedNever();
        });
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostAgentStatus> status = modelBuilder.Entity<HostAgentStatus>();
        status.ToTable("HostAgentStatuses");
        status.HasKey(x => x.Id).IsClustered(false);
        status.Property(x => x.Id).ValueGeneratedNever();
        status.Property(x => x.RowId).UseIdentityColumn();
        status.HasIndex(x => x.RowId).IsUnique().IsClustered();
        status.HasIndex(x => x.DeviceId);
        status.Property(x => x.HeartbeatSafetyIntervalSeconds).HasDefaultValue(30);
        status.Property(x => x.AppliedConfigurationRevision).HasMaxLength(64);
        status.Property(x => x.QueueCapacityAppliedRevision).HasMaxLength(64);
        status.Property(x => x.InventoryConfigurationJson).HasMaxLength(2048);
        status.Property(x => x.IntegrityConfigurationJson).HasMaxLength(512);
        status.Property(x => x.BaselineConfigurationJson).HasMaxLength(512);
        status.Property(x => x.RuntimeVersion).HasMaxLength(128);
        status.Property(x => x.RuntimeIdentifier).HasMaxLength(32).IsUnicode(false);
        status.Property(x => x.RuntimeModuleFailuresJson).HasMaxLength(1024);
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostInboxState> inbox = modelBuilder.Entity<HostInboxState>();
        inbox.ToTable("HostInboxStates");
        inbox.HasKey(x => x.Id).IsClustered(false);
        inbox.Property(x => x.Id).ValueGeneratedNever();
        inbox.Property(x => x.RowId).UseIdentityColumn();
        inbox.HasIndex(x => x.RowId).IsUnique().IsClustered();
        // Serve device history from immutable registration fields without scanning the replay state updated on every batch.
        inbox.HasIndex(x => new { x.DeviceId, x.DeviceGeneration }).IncludeProperties(x => x.Id);
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentReplayPolicy> replay = modelBuilder.Entity<AgentReplayPolicy>();
        replay.ToTable("ReplayPolicies", table =>
        {
            table.HasCheckConstraint("CK_ReplayPolicies_Id_NotEmpty", "[Id] <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("CK_ReplayPolicies_Scope", "[Scope] = 1");
            table.HasCheckConstraint("CK_ReplayPolicies_ReplayWindowSeconds", "[ReplayWindowSeconds] BETWEEN 1 AND 2592000");
            table.HasCheckConstraint("CK_ReplayPolicies_ReceiptRetentionDays", "[ReceiptRetentionDays] BETWEEN 1 AND 3650");
            table.HasCheckConstraint("CK_ReplayPolicies_WindowWithinRetention", "CAST([ReceiptRetentionDays] AS bigint) * 86400 >= CAST([ReplayWindowSeconds] AS bigint) + 300");
            table.HasCheckConstraint("CK_ReplayPolicies_InboxTimes", "([CleanupCutoverAt] IS NULL AND [InboxSettingsChangedAt] IS NULL) OR ([Phase] = 2 AND [CleanupCutoverAt] IS NOT NULL AND [InboxSettingsChangedAt] IS NOT NULL AND [InboxSettingsChangedAt] >= [CleanupCutoverAt] AND [CleanupCutoverAt] >= [EnforcedAt])");
            table.HasCheckConstraint("CK_ReplayPolicies_LegacyDeadline", "([CleanupCutoverAt] IS NULL AND [LegacyReceiptsRetainUntil] IS NULL) OR ([CleanupCutoverAt] IS NOT NULL AND [LegacyReceiptsRetainUntil] IS NOT NULL AND [LegacyReceiptsRetainUntil] >= [CleanupCutoverAt])");
            table.HasCheckConstraint("CK_ReplayPolicies_Phase", "([Phase] = 0 AND [FreshInstallation] = 0 AND [ActivatedAt] IS NULL AND [GraceUntil] IS NULL AND [EnforcedAt] IS NULL) OR ([Phase] = 1 AND [FreshInstallation] = 0 AND [ActivatedAt] IS NOT NULL AND [GraceUntil] IS NOT NULL AND [GraceUntil] > [ActivatedAt] AND [EnforcedAt] IS NULL) OR ([Phase] = 2 AND [ActivatedAt] IS NOT NULL AND [EnforcedAt] IS NOT NULL AND (([FreshInstallation] = 1 AND [GraceUntil] IS NULL AND [EnforcedAt] = [ActivatedAt]) OR ([FreshInstallation] = 0 AND [GraceUntil] IS NOT NULL AND [GraceUntil] > [ActivatedAt] AND [EnforcedAt] >= [GraceUntil])))");
        });
        replay.HasKey(x => x.Id).IsClustered(false);
        replay.Property(x => x.Id).ValueGeneratedNever();
        replay.Property(x => x.RowId).UseIdentityColumn();
        replay.HasIndex(x => x.RowId).IsUnique().IsClustered();
        replay.HasIndex(x => x.Scope).IsUnique();
        replay.Property(x => x.Version).IsRowVersion();
        replay.Property(x => x.ReplayWindowSeconds).HasDefaultValue(86400);
        replay.Property(x => x.ReceiptRetentionDays).HasDefaultValue(7);

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentReplayGeneration> generation = modelBuilder.Entity<AgentReplayGeneration>();
        generation.ToTable("ReplayGenerations", table => table.HasCheckConstraint("CK_ReplayGenerations_WindowSeconds", "[WindowSeconds] BETWEEN 1 AND 2592000"));
        generation.HasKey(x => x.RowId).IsClustered();
        generation.Property(x => x.RowId).UseIdentityColumn();
        generation.HasIndex(x => new { x.PolicyId, x.ValidThrough }).IncludeProperties(x => x.WindowSeconds);
        generation.HasOne<AgentReplayPolicy>().WithMany().HasForeignKey(x => x.PolicyId).OnDelete(DeleteBehavior.NoAction);

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<ReceivedBatch> batch = modelBuilder.Entity<ReceivedBatch>();
        batch.ToTable("ReceivedBatches");
        batch.HasKey(x => x.RowId).IsClustered();
        batch.Property(x => x.RowId).UseIdentityColumn();
        batch.Property(x => x.Digest).HasColumnType("binary(32)").IsRequired();
        batch.Property<bool>("PendingDelivery").HasDefaultValue(false);
        batch.HasIndex(x => new { x.AgentId, x.BatchId }).IsUnique().IncludeProperties(x => x.ByteCount);
        batch.HasIndex(x => new { x.AgentId, x.ReceivedAt, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostLogMessageId> logId = modelBuilder.Entity<HostLogMessageId>();
        logId.ToTable("HostLogMessageIds");
        logId.HasKey(x => new { x.AgentId, x.MessageId }).IsClustered();
        logId.HasIndex(x => x.ReceivedAt);

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostSecurityBatch> securityBatch = modelBuilder.Entity<HostSecurityBatch>();
        securityBatch.ToTable("HostSecurityBatches");
        securityBatch.HasKey(x => x.RowId).IsClustered();
        securityBatch.Property(x => x.RowId).UseIdentityColumn();
        securityBatch.Property(x => x.Kind).HasMaxLength(32).IsRequired();
        securityBatch.Property(x => x.Payload).IsRequired();
        securityBatch.HasIndex(x => new { x.AgentId, x.BatchId }).IsUnique();
        securityBatch.HasIndex(x => new { x.AgentId, x.InventorySnapshotId, x.InventorySource, x.InventoryDeliveryId })
            .HasFilter("[InventorySnapshotId] IS NOT NULL");
        securityBatch.HasIndex(x => x.InventoryDeliveryId).HasFilter("[InventoryDeliveryId] IS NOT NULL");

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentUpdateReceipt> updateReceipt = modelBuilder.Entity<AgentUpdateReceipt>();
        updateReceipt.ToTable("UpdateReceipts", table => table.HasCheckConstraint("CK_UpdateReceipts_Result",
            "[Sequence] > 0 AND [Result] IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 10) AND ([Failure] IS NULL OR [Failure] IN (1, 2, 3)) AND ([Result] IN (2, 3, 10) OR ([RetryAllowed] = 0 AND [Failure] IS NULL))"));
        updateReceipt.HasKey(x => x.RowId).IsClustered();
        updateReceipt.Property(x => x.RowId).UseIdentityColumn();
        updateReceipt.HasIndex(x => new { x.AgentId, x.MessageId }).IsUnique();
        updateReceipt.HasIndex(x => new { x.AgentId, x.ReceivedAt, x.RowId });
        updateReceipt.HasIndex(x => new { x.UpdateId, x.Sequence }).IsUnique();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<RuntimeObservation> observation = modelBuilder.Entity<RuntimeObservation>();
        observation.ToTable("RuntimeObservations");
        observation.HasKey(x => x.RowId).IsClustered();
        observation.Property(x => x.RowId).UseIdentityColumn();
        observation.Property(x => x.OperatingSystem).HasMaxLength(256).IsRequired();
        observation.Property(x => x.Architecture).HasMaxLength(32).IsRequired();
        observation.Property(x => x.RuntimeVersion).HasMaxLength(128).IsRequired();
        observation.HasIndex(x => new { x.AgentId, x.MessageId }).IsUnique();
        observation.HasIndex(x => new { x.AgentId, x.OccurredAt, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostMetric> metric = modelBuilder.Entity<HostMetric>();
        metric.ToTable("HostMetrics");
        modelBuilder.Entity<VmInventory>(inventory =>
        {
            inventory.ToTable("VmInventories");
            inventory.HasKey(x => x.AgentId);
            inventory.Property(x => x.AgentId).ValueGeneratedNever();
        });
        metric.HasKey(x => x.RowId).IsClustered();
        metric.Property(x => x.RowId).UseIdentityColumn();
        metric.Property(x => x.Source).HasMaxLength(128).IsRequired();
        metric.Property(x => x.Dimension).HasMaxLength(256);
        metric.HasIndex(x => new { x.AgentId, x.MessageId }).IsUnique();
        metric.HasIndex(x => new { x.AgentId, x.OccurredAt, x.RowId });
        metric.HasIndex(x => new { x.AgentId, x.Kind, x.OccurredAt, x.RowId });
        metric.HasIndex(x => x.RowId).HasFilter("[Aggregated] = 0").HasDatabaseName("IX_HostMetrics_Unaggregated");
        metric.HasIndex(x => new { x.OccurredAt, x.RowId }).HasDatabaseName("IX_HostMetrics_Retention");

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostMetricRollup> rollup = modelBuilder.Entity<HostMetricRollup>();
        rollup.ToTable("HostMetricRollups");
        rollup.HasKey(x => x.RowId).IsClustered();
        rollup.Property(x => x.RowId).UseIdentityColumn();
        rollup.Property(x => x.Source).HasMaxLength(128).IsRequired();
        rollup.Property(x => x.Dimension).HasMaxLength(256);
        rollup.Property(x => x.SourceBytes).HasColumnType("varbinary(256)")
            .HasComputedColumnSql("CONVERT(varbinary(256), [Source])", stored: false);
        rollup.Property(x => x.DimensionBytes).HasColumnType("varbinary(512)")
            .HasComputedColumnSql("CONVERT(varbinary(512), [Dimension])", stored: false);
        rollup.HasIndex(x => new { x.AgentId, x.Kind, x.WindowStart, x.SourceBytes, x.DimensionBytes }).IsUnique().HasFilter(null);
        rollup.HasIndex(x => new { x.WindowStart, x.RowId }).HasDatabaseName("IX_HostMetricRollups_Retention");

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostLogSource> logSource = modelBuilder.Entity<HostLogSource>();
        logSource.ToTable("HostLogSources");
        logSource.HasKey(x => x.Id).IsClustered(false);
        logSource.Property(x => x.Id).ValueGeneratedNever();
        logSource.Property(x => x.Generation).ValueGeneratedNever();
        logSource.Property(x => x.RowId).UseIdentityColumn();
        logSource.HasIndex(x => x.RowId).IsUnique().IsClustered();
        logSource.HasIndex(x => new { x.DeviceId, x.RetiredAt });
        logSource.Property(x => x.Name).HasMaxLength(256).IsRequired();
        logSource.Property(x => x.Target).HasMaxLength(1024).IsRequired();
        logSource.Property(x => x.Version).IsRowVersion();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostLogSourceAudit> logSourceAudit = modelBuilder.Entity<HostLogSourceAudit>();
        logSourceAudit.ToTable("HostLogSourceAudits");
        logSourceAudit.HasKey(x => x.RowId).IsClustered();
        logSourceAudit.Property(x => x.RowId).UseIdentityColumn();
        logSourceAudit.Property(x => x.Version).HasColumnType("binary(8)").IsRequired();
        logSourceAudit.HasIndex(x => new { x.DeviceId, x.OccurredAt, x.RowId });
        logSourceAudit.HasIndex(x => new { x.OccurredAt, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentSetting> setting = modelBuilder.Entity<AgentSetting>();
        setting.ToTable("Settings", table => table.HasCheckConstraint("CK_AgentSettings_Id_NotEmpty", "[Id] <> '00000000-0000-0000-0000-000000000000'"));
        setting.HasKey(x => x.Id).IsClustered(false);
        setting.Property(x => x.Id).ValueGeneratedNever();
        setting.Property(x => x.RowId).UseIdentityColumn();
        setting.HasIndex(x => x.RowId).IsUnique().IsClustered();
        setting.HasIndex(x => x.DeviceId).IsUnique().HasFilter(null);
        setting.Property(x => x.Version).IsRowVersion();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentSettingAudit> settingAudit = modelBuilder.Entity<AgentSettingAudit>();
        settingAudit.ToTable("SettingAudits");
        settingAudit.HasKey(x => x.RowId).IsClustered();
        settingAudit.Property(x => x.RowId).UseIdentityColumn();
        settingAudit.Property(x => x.EffectiveRevision).HasMaxLength(64).IsRequired();
        settingAudit.Property(x => x.ChangeVersion).HasColumnType("binary(8)").IsRequired();
        settingAudit.HasIndex(x => new { x.DeviceId, x.OccurredAt, x.RowId });
        settingAudit.HasIndex(x => new { x.OccurredAt, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentQueueCapacitySetting> capacity = modelBuilder.Entity<AgentQueueCapacitySetting>();
        capacity.ToTable("QueueCapacitySettings", table => table.HasCheckConstraint("CK_QueueCapacitySettings_Id_NotEmpty", "[Id] <> '00000000-0000-0000-0000-000000000000'"));
        capacity.HasKey(x => x.Id).IsClustered(false);
        capacity.Property(x => x.Id).ValueGeneratedNever();
        capacity.Property(x => x.RowId).UseIdentityColumn();
        capacity.HasIndex(x => x.RowId).IsUnique().IsClustered();
        capacity.HasIndex(x => x.DeviceId).IsUnique().HasFilter(null);
        capacity.Property(x => x.Version).IsRowVersion();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentQueueCapacityAudit> capacityAudit = modelBuilder.Entity<AgentQueueCapacityAudit>();
        capacityAudit.ToTable("QueueCapacityAudits");
        capacityAudit.HasKey(x => x.RowId).IsClustered();
        capacityAudit.Property(x => x.RowId).UseIdentityColumn();
        capacityAudit.Property(x => x.EffectiveRevision).HasMaxLength(64).IsRequired();
        capacityAudit.Property(x => x.ChangeVersion).HasColumnType("binary(8)").IsRequired();
        capacityAudit.HasIndex(x => new { x.DeviceId, x.OccurredAt, x.RowId });
        capacityAudit.HasIndex(x => new { x.OccurredAt, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostMetricThreshold> threshold = modelBuilder.Entity<HostMetricThreshold>();
        threshold.ToTable("HostMetricThresholds", table =>
        {
            table.HasCheckConstraint("CK_HostMetricThresholds_Id_NotEmpty", "[Id] <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("CK_HostMetricThresholds_Comparison", "[Comparison] IN (1, 2)");
            table.HasCheckConstraint("CK_HostMetricThresholds_Freshness", "[FreshnessSeconds] BETWEEN 30 AND 86400");
            table.HasCheckConstraint("CK_HostMetricThresholds_Value", "[Value] >= 0 AND [Value] <= 1e30");
        });
        threshold.HasKey(x => x.Id).IsClustered(false);
        threshold.Property(x => x.Id).ValueGeneratedNever();
        threshold.Property(x => x.RowId).UseIdentityColumn();
        threshold.HasIndex(x => x.RowId).IsUnique().IsClustered();
        threshold.HasIndex(x => new { x.DeviceId, x.SeriesHash }).IsUnique();
        threshold.Property(x => x.SeriesHash).HasColumnType("binary(32)").IsRequired();
        threshold.Property(x => x.Source).HasMaxLength(128).IsRequired();
        threshold.Property(x => x.Dimension).HasMaxLength(256);
        threshold.Property(x => x.Version).IsRowVersion();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HostMetricThresholdAudit> thresholdAudit = modelBuilder.Entity<HostMetricThresholdAudit>();
        thresholdAudit.ToTable("HostMetricThresholdAudits");
        thresholdAudit.HasKey(x => x.RowId).IsClustered();
        thresholdAudit.Property(x => x.RowId).UseIdentityColumn();
        thresholdAudit.Property(x => x.Source).HasMaxLength(128);
        thresholdAudit.Property(x => x.Dimension).HasMaxLength(256);
        thresholdAudit.Property(x => x.Version).HasColumnType("binary(8)").IsRequired();
        thresholdAudit.HasIndex(x => new { x.DeviceId, x.OccurredAt, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentMetricSetting> metricSetting = modelBuilder.Entity<AgentMetricSetting>();
        metricSetting.ToTable("MetricSettings", table => table.HasCheckConstraint("CK_MetricSettings_Id_NotEmpty", "[Id] <> '00000000-0000-0000-0000-000000000000'"));
        metricSetting.HasKey(x => x.Id).IsClustered(false);
        metricSetting.Property(x => x.Id).ValueGeneratedNever();
        metricSetting.Property(x => x.RowId).UseIdentityColumn();
        metricSetting.HasIndex(x => x.RowId).IsUnique().IsClustered();
        metricSetting.HasIndex(x => x.DeviceId).IsUnique().HasFilter(null);
        metricSetting.Property(x => x.Version).IsRowVersion();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AgentMetricSettingAudit> metricAudit = modelBuilder.Entity<AgentMetricSettingAudit>();
        metricAudit.ToTable("MetricSettingAudits");
        metricAudit.HasKey(x => x.RowId).IsClustered();
        metricAudit.Property(x => x.RowId).UseIdentityColumn();
        metricAudit.Property(x => x.EffectiveCpuMillisecondsPerMinute).HasDefaultValue(3000);
        metricAudit.Property(x => x.EffectiveWorkingSetLimitMiB).HasDefaultValue(512);
        metricAudit.Property(x => x.EffectiveProcessCollectionBudgetMs).HasDefaultValue(2000);
        metricAudit.Property(x => x.EffectiveIoLimitMiBPerMinute).HasDefaultValue(64);
        metricAudit.Property(x => x.EffectiveRevision).HasMaxLength(64).IsRequired();
        metricAudit.Property(x => x.ChangeVersion).HasColumnType("binary(8)").IsRequired();
        metricAudit.HasIndex(x => new { x.DeviceId, x.OccurredAt, x.RowId });
        metricAudit.HasIndex(x => new { x.OccurredAt, x.RowId });
    }
}

public sealed class HostMonitoringDesignTimeFactory : IDesignTimeDbContextFactory<HostMonitoringDbContext>
{
    public HostMonitoringDbContext CreateDbContext(string[] args) => new(
        new DbContextOptionsBuilder<HostMonitoringDbContext>()
            .UseSqlServer("Server=(localdb)\\MSSQLLocalDB;Database=Vigiloom_Host_Development;Integrated Security=true;Encrypt=false",
                sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                    .MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent"))
            .Options);
}
