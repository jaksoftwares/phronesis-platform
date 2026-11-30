using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Staff;

namespace Phronesis.Infrastructure.Persistence.Configurations.Staff;

internal sealed class DepartmentConfiguration : IEntityTypeConfiguration<Department>
{
    public void Configure(EntityTypeBuilder<Department> builder)
    {
        builder.ToTable("departments", Schemas.Org);
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Name).HasMaxLength(Department.MaxNameLength);
        builder.Property(d => d.NormalizedName).HasMaxLength(Department.MaxNameLength);
        builder.HasIndex(d => d.NormalizedName).IsUnique();
    }
}

internal sealed class StaffProfileConfiguration : IEntityTypeConfiguration<StaffProfile>
{
    public void Configure(EntityTypeBuilder<StaffProfile> builder)
    {
        builder.ToTable("staff_profiles", Schemas.Org);
        builder.HasKey(p => p.Id);
        builder.HasIndex(p => p.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(p => p.InvitedBy).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Department>().WithMany().HasForeignKey(p => p.DepartmentId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(p => p.JobTitle).HasMaxLength(StaffProfile.MaxJobTitleLength);
    }
}

internal sealed class StaffInvitationConfiguration : IEntityTypeConfiguration<StaffInvitation>
{
    public void Configure(EntityTypeBuilder<StaffInvitation> builder)
    {
        builder.ToTable("staff_invitations", Schemas.Org);
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Email).HasMaxLength(EmailAddress.MaxLength);
        builder.Property(i => i.NormalizedEmail).HasMaxLength(EmailAddress.MaxLength);
        builder.HasIndex(i => i.NormalizedEmail);
        builder.Property(i => i.DisplayName).HasMaxLength(User.MaxDisplayNameLength);
        builder.Property(i => i.JobTitle).HasMaxLength(StaffProfile.MaxJobTitleLength);

        // SHA-256 hex digest of the current link.
        builder.Property(i => i.TokenHash).HasMaxLength(64).IsFixedLength();
        builder.HasIndex(i => i.TokenHash).IsUnique();

        builder.PrimitiveCollection(i => i.RoleKeys).HasField("_roleKeys").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("role_keys");

        builder.HasOne<User>().WithMany().HasForeignKey(i => i.InvitedBy).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.RevokedBy).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Department>().WithMany().HasForeignKey(i => i.DepartmentId).OnDelete(DeleteBehavior.Restrict);
    }
}
