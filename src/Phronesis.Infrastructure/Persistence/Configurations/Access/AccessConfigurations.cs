using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;

namespace Phronesis.Infrastructure.Persistence.Configurations.Access;

internal sealed class RoleConfiguration : IEntityTypeConfiguration<Role>
{
    public void Configure(EntityTypeBuilder<Role> builder)
    {
        builder.ToTable("roles", Schemas.Access);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Key).HasMaxLength(Role.MaxKeyLength);
        builder.HasIndex(r => r.Key).IsUnique();
        builder.Property(r => r.Name).HasMaxLength(100);
        builder.Property(r => r.Description).HasMaxLength(500);
        builder.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Ignore(r => r.RequiresMfa);

        builder.OwnsMany(r => r.Permissions, permission =>
        {
            permission.ToTable("role_permissions", Schemas.Access);
            permission.WithOwner().HasForeignKey("RoleId");
            permission.Property(p => p.PermissionCode).HasMaxLength(100);
            permission.HasKey("RoleId", nameof(RoleGrant.PermissionCode));
            permission.HasOne<PermissionRecord>().WithMany().HasForeignKey(p => p.PermissionCode).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Navigation(r => r.Permissions).HasField("_permissions").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class RoleAssignmentConfiguration : IEntityTypeConfiguration<RoleAssignment>
{
    public void Configure(EntityTypeBuilder<RoleAssignment> builder)
    {
        builder.ToTable("user_roles", Schemas.Access);
        builder.HasKey(a => a.Id);
        builder.HasIndex(a => new { a.UserId, a.RoleId }).IsUnique();
        builder.HasIndex(a => a.RoleId);

        // Deleting a user is not a product operation (accounts are deactivated), so nothing cascades.
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Role>().WithMany().HasForeignKey(a => a.RoleId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.AssignedBy).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>
/// The permission catalogue as reference rows, so <c>role_permissions</c> can only name real codes.
/// Written only by the seeder from <c>Permissions.Catalogue</c>; not a domain concept of its own.
/// </summary>
internal sealed class PermissionRecord
{
    public string Code { get; set; } = string.Empty;

    public string Module { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;
}

internal sealed class PermissionRecordConfiguration : IEntityTypeConfiguration<PermissionRecord>
{
    public void Configure(EntityTypeBuilder<PermissionRecord> builder)
    {
        builder.ToTable("permissions", Schemas.Access);
        builder.HasKey(p => p.Code);
        builder.Property(p => p.Code).HasMaxLength(100);
        builder.Property(p => p.Module).HasMaxLength(50);
        builder.Property(p => p.Description).HasMaxLength(500);
    }
}
