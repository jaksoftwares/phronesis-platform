using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Domain.Identity;

namespace Phronesis.Infrastructure.Persistence.Configurations.Identity;

internal sealed class PasswordCredentialConfiguration : IEntityTypeConfiguration<PasswordCredential>
{
    public void Configure(EntityTypeBuilder<PasswordCredential> builder)
    {
        builder.ToTable("password_credentials", Schemas.Identity);
        builder.HasKey(c => c.Id);
        builder.HasIndex(c => c.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(c => c.Hash).HasMaxLength(500);
    }
}

internal sealed class SessionConfiguration : IEntityTypeConfiguration<Session>
{
    public void Configure(EntityTypeBuilder<Session> builder)
    {
        builder.ToTable("sessions", Schemas.Identity);
        builder.HasKey(s => s.Id);
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(s => s.UserId);

        // SHA-256 hex digests.
        builder.Property(s => s.TokenHash).HasMaxLength(64).IsFixedLength();
        builder.HasIndex(s => s.TokenHash).IsUnique();

        builder.Property(s => s.EndReason).HasConversion<string>().HasMaxLength(30);
        builder.Property(s => s.UserAgent).HasMaxLength(SessionPolicy.MaxUserAgentLength);
        builder.Property(s => s.IpAddress).HasMaxLength(45);
        builder.Ignore(s => s.RefreshExpiresAt);

        builder.OwnsMany(s => s.RetiredTokens, retired =>
        {
            retired.ToTable("session_retired_tokens", Schemas.Identity);
            retired.WithOwner().HasForeignKey("SessionId");
            retired.Property(t => t.TokenHash).HasMaxLength(64).IsFixedLength();
            retired.HasKey(nameof(RetiredRefreshToken.TokenHash));
        });
        builder.Navigation(s => s.RetiredTokens).HasField("_retiredTokens").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class SecurityEventConfiguration : IEntityTypeConfiguration<SecurityEvent>
{
    public void Configure(EntityTypeBuilder<SecurityEvent> builder)
    {
        builder.ToTable("security_events", Schemas.Identity);
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Type).HasMaxLength(60);
        builder.Property(e => e.IpAddress).HasMaxLength(45);
        builder.Property(e => e.UserAgent).HasMaxLength(SessionPolicy.MaxUserAgentLength);
        builder.Property(e => e.Detail).HasMaxLength(SecurityEvent.MaxDetailLength);

        // No foreign key on user_id: failed attempts for unknown accounts have none, and the log must
        // outlive anything it refers to.
        builder.HasIndex(e => new { e.UserId, e.OccurredAt });
        builder.HasIndex(e => new { e.Type, e.OccurredAt });
    }
}
