using Microsoft.EntityFrameworkCore;
using Vigiloom.Operations.Domain;

namespace Vigiloom.Operations.Persistence;

public sealed class OperationsDbContext(DbContextOptions<OperationsDbContext> options) : DbContext(options)
{
    internal DbSet<OperationAuditRecord> AuditEvents => Set<OperationAuditRecord>();
    internal DbSet<AuditRetentionSetting> AuditRetentionSettings => Set<AuditRetentionSetting>();
    internal DbSet<WorkerDiagnosticSlot> WorkerDiagnosticSlots => Set<WorkerDiagnosticSlot>();
    internal DbSet<NetworkDiagnostic> NetworkDiagnostics => Set<NetworkDiagnostic>();
    internal DbSet<PingAlert> PingAlerts => Set<PingAlert>();
    internal DbSet<PingAlertEvent> PingAlertEvents => Set<PingAlertEvent>();
    internal DbSet<Notification> Notifications => Set<Notification>();
    internal DbSet<ServiceHealthAlert> ServiceHealthAlerts => Set<ServiceHealthAlert>();
    internal DbSet<LineSettings> LineSettings => Set<LineSettings>();
    internal DbSet<LineGroup> LineGroups => Set<LineGroup>();
    internal DbSet<LineDelivery> LineDeliveries => Set<LineDelivery>();
    internal DbSet<TimelineRecord> TimelineRecords => Set<TimelineRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("operations");
        modelBuilder.Entity<DeletedDevice>(entry =>
        {
            entry.ToTable("DeletedDevices");
            entry.HasKey(x => x.DeviceId);
            entry.Property(x => x.DeviceId).ValueGeneratedNever();
        });
        modelBuilder.Entity<DeletedApplication>(entry =>
        {
            entry.ToTable("DeletedApplications");
            entry.HasKey(x => x.ServiceId);
            entry.Property(x => x.ServiceId).ValueGeneratedNever();
        });
        modelBuilder.Entity<DeletedServiceInstance>(entry =>
        {
            entry.ToTable("DeletedServiceInstances");
            entry.HasKey(x => x.InstanceId);
            entry.Property(x => x.InstanceId).ValueGeneratedNever();
        });
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<NetworkDiagnostic> networkDiagnostic = modelBuilder.Entity<NetworkDiagnostic>();
        networkDiagnostic.ToTable("NetworkDiagnostics");
        networkDiagnostic.HasKey(x => x.Id).IsClustered(false);
        networkDiagnostic.Property(x => x.Id).ValueGeneratedNever();
        networkDiagnostic.Property(x => x.RowId).UseIdentityColumn();
        networkDiagnostic.HasIndex(x => x.RowId).IsUnique().IsClustered();
        networkDiagnostic.HasIndex(x => x.LeaseUntil);
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<TimelineRecord> timeline = modelBuilder.Entity<TimelineRecord>();
        timeline.ToTable("TimelineRecords");
        timeline.HasKey(x => x.RowId).IsClustered();
        timeline.Property(x => x.RowId).UseIdentityColumn();
        modelBuilder.Entity<TraceFailureInstance>(owner =>
        {
            owner.ToTable("TraceFailureInstances");
            owner.HasKey(x => new { x.TimelineRowId, x.InstanceId }).IsClustered();
            owner.HasIndex(x => x.InstanceId);
            owner.HasOne<TimelineRecord>().WithMany().HasForeignKey(x => x.TimelineRowId).OnDelete(DeleteBehavior.Cascade);
        });
        timeline.Property(x => x.MessageId).ValueGeneratedNever();
        timeline.Property(x => x.Source).HasMaxLength(32).IsRequired();
        timeline.Property(x => x.ResourceKind).HasMaxLength(16).IsRequired();
        timeline.Property(x => x.Summary).IsRequired();
        timeline.Property(x => x.Evidence).IsRequired();
        timeline.Property(x => x.Link).IsRequired();
        timeline.HasIndex(x => x.MessageId).IsUnique();
        timeline.Property(x => x.TraceId).HasColumnType("binary(16)");
        timeline.HasIndex(x => new { x.ResourceId, x.TraceId }).IsUnique().HasFilter("[TraceId] IS NOT NULL");
        // Match TimelineReader's page order and filter by group before loading evidence.
        timeline.HasIndex(x => new { x.Time, x.Source, x.RowId })
            .IsDescending(true, false, true)
            .IncludeProperties(x => new { x.ResourceKind, x.ResourceId })
            .UseDataCompression(DataCompressionType.Page);
        timeline.HasIndex(x => new { x.ResourceId, x.Time, x.RowId });
        // Seek each group member's security events without scanning the much larger log history.
        timeline.HasIndex(x => new { x.ResourceId, x.Time, x.Source, x.RowId })
            .HasDatabaseName("IX_TimelineRecords_Security")
            .IsDescending(false, true, false, true)
            .IncludeProperties(x => x.ResourceKind)
            .HasFilter("[Source] IN (N'integrity', N'sigma', N'vulnerability', N'baseline', N'ioc', N'yara')")
            .UseDataCompression(DataCompressionType.Page);
        // Host log pages and filters check device ownership by local log row.
        timeline.HasIndex(x => new { x.ResourceId, x.LocalLogRowId })
            .HasFilter("[Source] = N'host-log' AND [LocalLogRowId] IS NOT NULL")
            .UseDataCompression(DataCompressionType.Page);
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<OperationAuditRecord> audit = modelBuilder.Entity<OperationAuditRecord>();
        audit.ToTable("AuditEvents");
        audit.HasKey(x => x.RowId).IsClustered();
        audit.Property(x => x.RowId).UseIdentityColumn();
        audit.Property(x => x.Details).HasMaxLength(2048).IsRequired();
        audit.HasIndex(x => new { x.OccurredAt, x.RowId });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<AuditRetentionSetting> retention = modelBuilder.Entity<AuditRetentionSetting>();
        retention.ToTable("AuditRetentionSettings", table =>
        {
            table.HasCheckConstraint("CK_AuditRetentionSettings_Id", "[Id] <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("CK_AuditRetentionSettings_Slot", "[Slot] = 1");
            table.HasCheckConstraint("CK_AuditRetentionSettings_Days", "[Days] BETWEEN 1 AND 3650");
        });
        retention.HasKey(x => x.Id).IsClustered(false);
        retention.Property(x => x.Id).ValueGeneratedNever();
        retention.Property(x => x.RowId).UseIdentityColumn();
        retention.HasIndex(x => x.RowId).IsUnique().IsClustered();
        retention.HasIndex(x => x.Slot).IsUnique();
        retention.Property(x => x.Days).HasDefaultValue(365);
        retention.Property(x => x.Version).IsRowVersion();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<WorkerDiagnosticSlot> slot = modelBuilder.Entity<WorkerDiagnosticSlot>();
        slot.ToTable("WorkerDiagnosticSlots", table =>
        {
            table.HasCheckConstraint("CK_WorkerDiagnosticSlots_Slot", "[Slot] BETWEEN 1 AND 64");
            table.HasCheckConstraint("CK_WorkerDiagnosticSlots_Failures", "[PingFailures] >= 0 AND [SpeedFailures] >= 0");
        });
        slot.HasKey(x => x.Slot).IsClustered();
        slot.Property(x => x.Slot).ValueGeneratedNever();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingAlert> alert = modelBuilder.Entity<PingAlert>();
        alert.ToTable("PingAlerts");
        alert.HasKey(x => x.Id).IsClustered(false);
        alert.Property(x => x.Id).ValueGeneratedNever();
        alert.Property(x => x.RowId).UseIdentityColumn();
        alert.HasIndex(x => x.RowId).IsUnique().IsClustered();
        alert.Property(x => x.Target).HasMaxLength(253).IsRequired();
        alert.HasIndex(x => new { x.DeviceId, x.Target }).IsUnique().HasFilter("[RecoveredAt] IS NULL");
        alert.HasIndex(x => new { x.DeviceId, x.OpenedAt });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingAlertEvent> alertEvent = modelBuilder.Entity<PingAlertEvent>();
        alertEvent.ToTable("PingAlertEvents");
        alertEvent.HasKey(x => x.RowId).IsClustered();
        alertEvent.Property(x => x.RowId).UseIdentityColumn();
        alertEvent.Property(x => x.MessageId).ValueGeneratedNever();
        alertEvent.Property(x => x.DeviceName).HasMaxLength(256).IsRequired();
        alertEvent.Property(x => x.GroupsJson).IsRequired();
        alertEvent.HasIndex(x => x.MessageId).IsUnique();
        alertEvent.HasIndex(x => new { x.OccurredAt, x.RowId });
        alertEvent.HasIndex(x => new { x.AlertId, x.Generation }).IsUnique();
        alertEvent.HasOne<PingAlert>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PingTransitionCursor> pingCursor = modelBuilder.Entity<PingTransitionCursor>();
        pingCursor.ToTable("PingTransitionCursors");
        pingCursor.HasKey(x => x.RowId).IsClustered();
        pingCursor.Property(x => x.RowId).UseIdentityColumn();
        pingCursor.Property(x => x.Target).HasMaxLength(253).IsRequired();
        pingCursor.HasIndex(x => new { x.DeviceId, x.Target }).IsUnique();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<HealthTransitionCursor> healthCursor = modelBuilder.Entity<HealthTransitionCursor>();
        healthCursor.ToTable("HealthTransitionCursors");
        healthCursor.HasKey(x => x.RowId).IsClustered();
        healthCursor.Property(x => x.RowId).UseIdentityColumn();
        healthCursor.HasIndex(x => x.TargetId).IsUnique();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Notification> notification = modelBuilder.Entity<Notification>();
        notification.ToTable("Notifications");
        notification.HasKey(x => x.Id).IsClustered(false);
        notification.Property(x => x.Id).ValueGeneratedNever();
        notification.Property(x => x.RowId).UseIdentityColumn();
        notification.Property(x => x.MessageId).ValueGeneratedNever();
        notification.HasIndex(x => x.RowId).IsUnique().IsClustered();
        notification.HasIndex(x => x.MessageId).IsUnique();
        notification.HasIndex(x => new { x.OccurredAt, x.RowId });
        notification.Property(x => x.Source).HasMaxLength(64).IsRequired();
        notification.Property(x => x.Title).HasMaxLength(256).IsRequired();
        notification.Property(x => x.Detail).IsRequired();

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<ServiceHealthAlert> serviceAlert = modelBuilder.Entity<ServiceHealthAlert>();
        serviceAlert.ToTable("ServiceHealthAlerts");
        serviceAlert.HasKey(x => x.Id).IsClustered(false);
        serviceAlert.Property(x => x.Id).ValueGeneratedNever();
        serviceAlert.Property(x => x.RowId).UseIdentityColumn();
        serviceAlert.HasIndex(x => x.RowId).IsUnique().IsClustered();
        serviceAlert.HasIndex(x => x.TargetId).IsUnique().HasFilter("[RecoveredAt] IS NULL");
        serviceAlert.HasIndex(x => new { x.ServiceId, x.OpenedAt });

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<LineSettings> lineSettings = modelBuilder.Entity<LineSettings>();
        lineSettings.ToTable("LineSettings", table => table.HasCheckConstraint("CK_LineSettings_Slot", "[Slot] = 1"));
        lineSettings.HasKey(x => x.Id).IsClustered(false);
        lineSettings.Property(x => x.Id).ValueGeneratedNever();
        lineSettings.Property(x => x.RowId).UseIdentityColumn();
        lineSettings.HasIndex(x => x.RowId).IsUnique().IsClustered();
        lineSettings.HasIndex(x => x.Slot).IsUnique();
        lineSettings.Property(x => x.Slot).ValueGeneratedNever();
        lineSettings.Property(x => x.AggregationSeconds).HasDefaultValue(10).HasSentinel(-1);

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<LineGroup> lineGroup = modelBuilder.Entity<LineGroup>();
        lineGroup.ToTable("LineGroups");
        lineGroup.HasKey(x => x.Id).IsClustered(false);
        lineGroup.Property(x => x.Id).ValueGeneratedNever();
        lineGroup.Property(x => x.RowId).UseIdentityColumn();
        lineGroup.HasIndex(x => x.RowId).IsUnique().IsClustered();
        lineGroup.Property(x => x.ExternalId).HasMaxLength(128).IsRequired();
        lineGroup.HasIndex(x => x.ExternalId).IsUnique();
        lineGroup.Property(x => x.Name).HasMaxLength(256);

        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<LineDelivery> lineDelivery = modelBuilder.Entity<LineDelivery>();
        lineDelivery.ToTable("LineDeliveries");
        lineDelivery.HasKey(x => x.Id).IsClustered(false);
        lineDelivery.Property(x => x.Id).ValueGeneratedNever();
        lineDelivery.Property(x => x.RowId).UseIdentityColumn();
        lineDelivery.HasIndex(x => x.RowId).IsUnique().IsClustered();
        lineDelivery.HasIndex(x => new { x.NotificationId, x.GroupId }).IsUnique().HasFilter("[NotificationId] IS NOT NULL");
        lineDelivery.Property(x => x.Recipient).HasMaxLength(128).IsRequired();
        lineDelivery.Property(x => x.Text).HasMaxLength(5000).IsRequired();
        lineDelivery.Property(x => x.FailureCode).HasMaxLength(64);

    }
}
