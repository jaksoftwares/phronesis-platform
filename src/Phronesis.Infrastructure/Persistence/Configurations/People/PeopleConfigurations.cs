using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;

namespace Phronesis.Infrastructure.Persistence.Configurations.People;

internal sealed class LearnerProfileConfiguration : IEntityTypeConfiguration<LearnerProfile>
{
    public void Configure(EntityTypeBuilder<LearnerProfile> builder)
    {
        builder.ToTable("learners", Schemas.People);
        builder.HasKey(l => l.Id);
        builder.HasIndex(l => l.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(l => l.AdmissionNumber).HasMaxLength(20);
        builder.HasIndex(l => l.AdmissionNumber).IsUnique();
        builder.Property(l => l.Curriculum).HasConversion<string>().HasMaxLength(20);
        builder.Property(l => l.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(l => l.CountyCode);
        builder.PrimitiveCollection(l => l.SubjectCodes).HasField("_subjectCodes").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("subject_codes");
    }
}

internal sealed class GuardianProfileConfiguration : IEntityTypeConfiguration<GuardianProfile>
{
    public void Configure(EntityTypeBuilder<GuardianProfile> builder)
    {
        builder.ToTable("guardians", Schemas.People);
        builder.HasKey(g => g.Id);
        builder.HasIndex(g => g.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(g => g.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(g => g.PhoneNumber).HasMaxLength(16);
        builder.HasIndex(g => g.CountyCode);
    }
}
