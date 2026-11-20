using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Domain.Identity;

namespace Phronesis.Infrastructure.Persistence.Configurations.Identity;

internal sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.ToTable("users", Schemas.Identity, t =>
            t.HasCheckConstraint("ck_users_normalized_email_lower", "normalized_email = lower(normalized_email)"));
        builder.HasKey(u => u.Id);

        builder.Property(u => u.Email).HasMaxLength(EmailAddress.MaxLength);
        builder.Property(u => u.NormalizedEmail).HasMaxLength(EmailAddress.MaxLength);
        builder.HasIndex(u => u.NormalizedEmail).IsUnique();

        builder.Property(u => u.DisplayName).HasMaxLength(User.MaxDisplayNameLength);
        builder.Property(u => u.Status).HasConversion<string>().HasMaxLength(30);
        builder.HasIndex(u => u.Status);
        builder.Property(u => u.StatusReason).HasMaxLength(User.MaxReasonLength);

        builder.Ignore(u => u.CanSignIn);
    }
}
