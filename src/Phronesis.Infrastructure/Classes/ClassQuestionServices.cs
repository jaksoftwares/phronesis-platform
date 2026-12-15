using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Classes;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Classes;

internal sealed class ClassQuestionConfiguration : IEntityTypeConfiguration<ClassQuestion>
{
    public void Configure(EntityTypeBuilder<ClassQuestion> builder)
    {
        builder.ToTable("questions", Schemas.Classes);
        builder.HasKey(q => q.Id);
        builder.Property(q => q.AskedAs).HasConversion<string>().HasMaxLength(20);
        builder.Property(q => q.Body).HasMaxLength(ClassQuestion.MaxBodyLength);
        builder.Property(q => q.HiddenReason).HasMaxLength(ClassQuestion.MaxHideReasonLength);
        builder.Ignore(q => q.IsHidden);
        builder.HasIndex(q => new { q.OfferingId, q.AskedAt });
        builder.HasOne<ClassOffering>().WithMany().HasForeignKey(q => q.OfferingId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(q => q.Answers).WithOne().HasForeignKey(a => a.QuestionId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(q => q.Answers).HasField("_answers").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class ClassAnswerConfiguration : IEntityTypeConfiguration<ClassAnswer>
{
    public void Configure(EntityTypeBuilder<ClassAnswer> builder)
    {
        builder.ToTable("question_answers", Schemas.Classes);
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Body).HasMaxLength(ClassQuestion.MaxBodyLength);
        builder.Property(a => a.HiddenReason).HasMaxLength(ClassQuestion.MaxHideReasonLength);
        builder.Ignore(a => a.IsHidden);
        builder.HasIndex(a => new { a.QuestionId, a.CreatedAt });
    }
}

internal sealed class EfClassQuestionRepository(PhronesisDbContext db) : IClassQuestionRepository
{
    /// <summary>The most questions a class page shows.</summary>
    private const int PageLimit = 200;

    public void Add(ClassQuestion question) => db.Add(question);

    public Task<ClassQuestion?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<ClassQuestion>().Include(q => q.Answers).SingleOrDefaultAsync(q => q.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ClassQuestion>> ForOfferingAsync(Guid offeringId, bool includeHidden, CancellationToken cancellationToken) =>
        await db.Set<ClassQuestion>().AsNoTracking().Include(q => q.Answers)
            .Where(q => q.OfferingId == offeringId && (includeHidden || q.HiddenAt == null))
            .OrderByDescending(q => q.AskedAt).Take(PageLimit).AsSplitQuery()
            .ToListAsync(cancellationToken);

    public Task<int> OpenCountAsync(Guid offeringId, Guid userId, CancellationToken cancellationToken) =>
        db.Set<ClassQuestion>().CountAsync(q => q.OfferingId == offeringId && q.AskedByUserId == userId && q.AnsweredAt == null && q.HiddenAt == null, cancellationToken);
}

/// <summary>Reads a class's offering, sessions and bookings to say who belongs to it.</summary>
internal sealed class EfClassMembership(PhronesisDbContext db) : IClassMembership
{
    /// <summary>Bookings that gave the learner a place: not requests still waiting, nor cancelled ones.</summary>
    private static readonly BookingStatus[] Placed = [BookingStatus.Confirmed, BookingStatus.Scheduled, BookingStatus.Completed, BookingStatus.NoShow, BookingStatus.Excused];

    public async Task<ClassQaRole?> RoleAsync(Guid offeringId, Guid userId, CancellationToken cancellationToken)
    {
        if ((await TeachersAsync(offeringId, cancellationToken)).Contains(userId))
        {
            return ClassQaRole.Teacher;
        }

        var placed = db.Set<ClassBooking>().AsNoTracking().Where(b => b.OfferingId == offeringId && Placed.Contains(b.Status));
        if (await placed.AnyAsync(b => b.LearnerUserId == userId, cancellationToken))
        {
            return ClassQaRole.Learner;
        }

        return await placed.AnyAsync(b => b.BookedByUserId == userId, cancellationToken) ? ClassQaRole.Guardian : null;
    }

    public async Task<IReadOnlyList<Guid>> TeachersAsync(Guid offeringId, CancellationToken cancellationToken)
    {
        var offeringTeacher = await db.Set<ClassOffering>().AsNoTracking().Where(o => o.Id == offeringId).Select(o => o.TeacherUserId).SingleOrDefaultAsync(cancellationToken);
        var sessionTeachers = await db.Set<ClassSession>().AsNoTracking().Where(s => s.OfferingId == offeringId).Select(s => s.TeacherUserId).Distinct().ToListAsync(cancellationToken);
        return sessionTeachers.Concat(offeringTeacher is { } t ? [t] : []).Distinct().ToList();
    }

    public Task<string?> TitleAsync(Guid offeringId, CancellationToken cancellationToken) =>
        db.Set<ClassOffering>().AsNoTracking().Where(o => o.Id == offeringId).Select(o => o.Title).SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        var ids = userIds.ToList();
        return ids.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<User>().AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
    }
}
