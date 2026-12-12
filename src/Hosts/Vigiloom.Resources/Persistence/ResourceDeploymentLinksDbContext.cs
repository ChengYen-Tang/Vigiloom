using Microsoft.EntityFrameworkCore;
using Vigiloom.Resources.Domain;

namespace Vigiloom.Resources.Persistence;

/// <summary>Deployment relationships in the independent resource service database.</summary>
public sealed class ResourceDeploymentLinksDbContext(DbContextOptions<ResourceDeploymentLinksDbContext> options) : DbContext(options)
{
    public const string MigrationHistory = "__ResourceDeploymentMigrationsHistory";
    public DbSet<DeploymentLink> Links => Set<DeploymentLink>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => ConfigureLinks(modelBuilder);

    internal static void ConfigureLinks(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("resources");
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<DeploymentLink> link = modelBuilder.Entity<DeploymentLink>();
        link.ToTable("DeploymentLinks", table =>
        {
            table.HasCheckConstraint("CK_DeploymentLinks_Ids", "[Id] <> '00000000-0000-0000-0000-000000000000' AND [DeviceId] <> '00000000-0000-0000-0000-000000000000' AND [ServiceInstanceId] <> '00000000-0000-0000-0000-000000000000' AND [AttestedBy] <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("CK_DeploymentLinks_Period", "[EndedAt] IS NULL OR [EndedAt] >= [StartedAt]");
        });
        link.HasKey(x => x.Id).IsClustered(false);
        link.Property(x => x.Id).ValueGeneratedNever();
        link.Property(x => x.RowId).UseIdentityColumn();
        link.HasIndex(x => x.RowId).IsUnique().IsClustered();
        link.Property(x => x.Evidence).HasMaxLength(512).IsRequired();
        link.Property(x => x.Version).IsRowVersion();
        link.HasIndex(x => new { x.DeviceId, x.ServiceInstanceId }).IsUnique().HasFilter("[EndedAt] IS NULL");
        link.HasIndex(x => new { x.ServiceInstanceId, x.EndedAt });
    }
}
