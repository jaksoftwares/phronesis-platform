using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Assessments;
using Phronesis.Domain.Assessments;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Assessments;

internal sealed class EfAttemptRepository(PhronesisDbContext db) : IAttemptRepository
{
    public void Add(Attempt attempt) => db.Add(attempt);

    public Task<Attempt?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Attempt>().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Attempt>> ForLearnerAsync(Guid learnerUserId, Guid assessmentId, CancellationToken cancellationToken) =>
        await db.Set<Attempt>().Where(a => a.LearnerUserId == learnerUserId && a.AssessmentId == assessmentId)
            .OrderByDescending(a => a.Number).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Attempt>> ExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = now - Attempt.Grace;
        return await db.Set<Attempt>().Where(a => a.Status == AttemptStatus.InProgress && a.Deadline != null && a.Deadline < cutoff)
            .OrderBy(a => a.Deadline).Take(200).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Attempt>> AwaitingGradingAsync(int limit, CancellationToken cancellationToken) =>
        await db.Set<Attempt>().AsNoTracking().Where(a => a.Status == AttemptStatus.AwaitingGrading)
            .OrderBy(a => a.SubmittedAt).Take(limit).ToListAsync(cancellationToken);
}

internal sealed class AttemptConfiguration : IEntityTypeConfiguration<Attempt>
{
    public void Configure(EntityTypeBuilder<Attempt> builder)
    {
        builder.ToTable("attempts", Schemas.Assessment);
        builder.HasIndex(a => a.StartedAt);
        builder.HasIndex(a => a.SubmittedAt);
        builder.HasIndex(a => a.CompletedAt);
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.Score).HasPrecision(8, 2);
        builder.HasIndex(a => new { a.LearnerUserId, a.AssessmentId, a.Number }).IsUnique();
        builder.HasIndex(a => new { a.Status, a.Deadline });
        builder.HasIndex(a => new { a.Status, a.SubmittedAt });

        // Layout, answers and results are read and written with the attempt as a whole.
        builder.Property<List<QuestionLayout>>("_layout").AsJson("layout", []);
        builder.Property<List<SavedAnswer>>("_answers").AsJson("answers", []);
        builder.Property<List<ItemResult>>("_results").AsJson("results", []);
        builder.Ignore(a => a.Layout);
        builder.Ignore(a => a.Answers);
        builder.Ignore(a => a.Results);
    }
}
