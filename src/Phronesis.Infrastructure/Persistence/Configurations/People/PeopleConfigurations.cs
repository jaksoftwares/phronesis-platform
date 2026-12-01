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

internal sealed class GuardianLinkConfiguration : IEntityTypeConfiguration<GuardianLink>
{
    public void Configure(EntityTypeBuilder<GuardianLink> builder)
    {
        builder.ToTable("guardian_links", Schemas.People);
        builder.HasKey(l => l.Id);
        builder.HasOne<LearnerProfile>().WithMany().HasForeignKey(l => l.LearnerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(l => l.GuardianUserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(l => l.Initiator).HasConversion<string>().HasMaxLength(20);
        builder.Property(l => l.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(l => l.Relationship).HasConversion<string>().HasMaxLength(20);
        builder.Property(l => l.InvitedEmail).HasMaxLength(EmailAddress.MaxLength);
        builder.Property(l => l.TokenHash).HasMaxLength(64).IsFixedLength();
        builder.HasIndex(l => l.TokenHash).IsUnique();
        builder.HasIndex(l => l.LearnerId);
        builder.HasIndex(l => l.GuardianUserId);

        // One active link per learner and guardian pair.
        builder.HasIndex(l => new { l.LearnerId, l.GuardianUserId }).IsUnique().HasFilter("status = 'Active'");
        builder.Ignore(l => l.Visibility);
        builder.Ignore(l => l.HasConsent);
        builder.Ignore(l => l.IsActive);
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

internal sealed class TeacherProfileConfiguration : IEntityTypeConfiguration<TeacherProfile>
{
    public void Configure(EntityTypeBuilder<TeacherProfile> builder)
    {
        builder.ToTable("teachers", Schemas.People);
        builder.HasKey(t => t.Id);
        builder.HasIndex(t => t.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(t => t.PhoneNumber).HasMaxLength(16);
        builder.Property(t => t.Bio).HasMaxLength(TeacherProfile.MaxBioLength);
        builder.Property(t => t.TscNumber).HasMaxLength(10);
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(t => t.CountyCode);
        builder.HasIndex(t => t.Status);
        builder.Ignore(t => t.HasDetails);
        builder.Ignore(t => t.HasCompetences);
        builder.Ignore(t => t.CanTeach);
        builder.Ignore(t => t.IsBlocked);
        builder.Property(t => t.StatusBeforeSuspension).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.StandingReason).HasMaxLength(TeacherProfile.MaxReasonLength);

        builder.OwnsMany(t => t.Qualifications, q =>
        {
            q.ToJson("qualifications");
            q.Property(x => x.Title).HasMaxLength(TeacherProfile.MaxTextLength);
            q.Property(x => x.Institution).HasMaxLength(TeacherProfile.MaxTextLength);
        });
        builder.Navigation(t => t.Qualifications).HasField("_qualifications").UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.OwnsMany(t => t.Competences, c => c.ToJson("competences"));
        builder.Navigation(t => t.Competences).HasField("_competences").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class TeacherApplicationConfiguration : IEntityTypeConfiguration<TeacherApplication>
{
    public void Configure(EntityTypeBuilder<TeacherApplication> builder)
    {
        builder.ToTable("teacher_applications", Schemas.People);
        builder.HasKey(a => a.Id);
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.TeacherUserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(30);
        builder.HasIndex(a => new { a.Status, a.SubmittedAt });
        builder.Ignore(a => a.IsEditable);
        builder.Ignore(a => a.IsDecided);

        // At most one application in progress per person; decided ones stay for the record.
        builder.HasIndex(a => a.TeacherUserId).IsUnique().HasFilter("status NOT IN ('Approved', 'Rejected')").HasDatabaseName("ix_teacher_applications_one_open");

        builder.OwnsMany(a => a.History, h =>
        {
            h.ToTable("teacher_application_history", Schemas.People);
            h.WithOwner().HasForeignKey("application_id");
            h.HasKey(x => x.Id);
            h.Property(x => x.Id).ValueGeneratedNever();
            h.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            h.Property(x => x.Note).HasMaxLength(TeacherApplication.MaxNoteLength);
        });
        builder.Navigation(a => a.History).HasField("_history").UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.OwnsMany(a => a.Notes, n =>
        {
            n.ToTable("teacher_application_notes", Schemas.People);
            n.WithOwner().HasForeignKey("application_id");
            n.HasKey(x => x.Id);
            n.Property(x => x.Id).ValueGeneratedNever();
            n.Property(x => x.Text).HasMaxLength(TeacherApplication.MaxNoteLength);
        });
        builder.Navigation(a => a.Notes).HasField("_notes").UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(a => a.Checks);
        builder.PrimitiveCollection<List<string>>("_checks").HasColumnName("checks");
        builder.Property(a => a.MeetLink).HasMaxLength(200);
        builder.HasIndex(a => a.AssignedReviewerId);
    }
}

internal sealed class TeacherDocumentConfiguration : IEntityTypeConfiguration<TeacherDocument>
{
    public void Configure(EntityTypeBuilder<TeacherDocument> builder)
    {
        builder.ToTable("teacher_documents", Schemas.People);
        builder.HasKey(d => d.Id);
        builder.HasOne<TeacherApplication>().WithMany().HasForeignKey(d => d.ApplicationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(d => d.TeacherUserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(d => d.Type).HasConversion<string>().HasMaxLength(30);
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.StorageKey).HasMaxLength(200);
        builder.HasIndex(d => d.StorageKey).IsUnique();
        builder.Property(d => d.ContentType).HasMaxLength(100);
        builder.Property(d => d.Sha256).HasMaxLength(64).IsFixedLength();
        builder.Property(d => d.OriginalName).HasMaxLength(255);
        builder.Property(d => d.ReviewNote).HasMaxLength(TeacherDocument.MaxNoteLength);
        builder.HasIndex(d => d.ApplicationId);
        builder.Ignore(d => d.CountsTowardsRequirements);
    }
}
