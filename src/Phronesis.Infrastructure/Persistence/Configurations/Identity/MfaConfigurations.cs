using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Domain.Identity;

namespace Phronesis.Infrastructure.Persistence.Configurations.Identity;

internal sealed class AuthenticatorConfiguration : IEntityTypeConfiguration<Authenticator>
{
    public void Configure(EntityTypeBuilder<Authenticator> builder)
    {
        builder.ToTable("authenticators", Schemas.Identity);
        builder.HasKey(a => a.Id);
        builder.HasIndex(a => a.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(a => a.ProtectedSecret).HasMaxLength(200);
        builder.Ignore(a => a.IsConfirmed);
        builder.Ignore(a => a.RecoveryCodesLeft);

        builder.OwnsMany(a => a.RecoveryCodes, code =>
        {
            code.ToTable("recovery_codes", Schemas.Identity);
            code.WithOwner().HasForeignKey("AuthenticatorId");
            code.Property(c => c.CodeHash).HasMaxLength(64).IsFixedLength();
            code.HasKey("AuthenticatorId", nameof(RecoveryCode.CodeHash));
        });
        builder.Navigation(a => a.RecoveryCodes).HasField("_recoveryCodes").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class MfaChallengeConfiguration : IEntityTypeConfiguration<MfaChallenge>
{
    public void Configure(EntityTypeBuilder<MfaChallenge> builder)
    {
        builder.ToTable("mfa_challenges", Schemas.Identity);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.TokenHash).HasMaxLength(64).IsFixedLength();
        builder.HasIndex(c => c.TokenHash).IsUnique();
        builder.Property(c => c.Purpose).HasConversion<string>().HasMaxLength(20);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(c => c.UserId);
    }
}
