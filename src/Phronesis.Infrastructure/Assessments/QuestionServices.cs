using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Assessments;
using Phronesis.Application.Content;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Content;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Assessments;

internal sealed class EfQuestionRepository(PhronesisDbContext db) : IQuestionRepository
{
    public void Add(Question question) => db.Add(question);

    public Task<Question?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Question>().Include(q => q.Versions).SingleOrDefaultAsync(q => q.Id == id, cancellationToken);
}

internal sealed class EfQuestionReader(PhronesisDbContext db, ICurriculumCatalogue catalogue, IClassificationLookup lookup) : IQuestionReader
{
    private const int SummaryStemLength = 200;

    public async Task<QuestionDetail?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var question = await db.Set<Question>().AsNoTracking().Include(q => q.Versions).SingleOrDefaultAsync(q => q.Id == id, cancellationToken);
        if (question is null)
        {
            return null;
        }

        var name = await db.Set<User>().AsNoTracking().Where(u => u.Id == question.AuthorUserId).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken);
        var current = question.Current;
        var classification = await ClassificationNames.NameAsync(
            db, catalogue, lookup, question.Grades, question.SubjectCodes, question.TopicIds, question.ObjectiveIds, question.Tags, cancellationToken);
        return new QuestionDetail(
            question.Id,
            question.Reference,
            question.Status,
            new ResourceAuthor(question.AuthorUserId, name ?? string.Empty),
            new QuestionContentView(current.Number, current.Type, current.Stem, current.Marks, current.Difficulty, current.Explanation, current.GradingGuide, current.Key, current.IsLocked),
            classification,
            question.Versions.OrderBy(v => v.Number).Select(v => new QuestionVersionSummary(v.Number, v.IsLocked, v.CreatedAt)).ToList(),
            question.CreatedAt,
            question.UpdatedAt);
    }

    public async Task<PagedResult<QuestionSummary>> ListAsync(QuestionFilter filter, PageRequest page, CancellationToken cancellationToken)
    {
        // The current version is the highest-numbered one; filters on content (type, difficulty, words) apply to it.
        var query = from q in db.Set<Question>().AsNoTracking()
                    from v in db.Set<QuestionVersion>().AsNoTracking()
                    where v.QuestionId == q.Id && v.Number == db.Set<QuestionVersion>().Where(x => x.QuestionId == q.Id).Max(x => x.Number)
                    select new { q, v };
        if (filter.AuthorUserId is { } author)
        {
            query = query.Where(x => x.q.AuthorUserId == author);
        }

        if (!filter.IncludeArchived)
        {
            query = query.Where(x => x.q.Status == QuestionStatus.Active);
        }

        if (filter.Type is { } type)
        {
            query = query.Where(x => x.v.Type == type);
        }

        if (filter.Difficulty is { } difficulty)
        {
            query = query.Where(x => x.v.Difficulty == difficulty);
        }

        if (filter.Grade is { } grade)
        {
            query = query.Where(x => x.q.Grades.Contains(grade));
        }

        if (!string.IsNullOrWhiteSpace(filter.SubjectCode))
        {
            var code = filter.SubjectCode.Trim();
            query = query.Where(x => x.q.SubjectCodes.Contains(code));
        }

        if (filter.TopicId is { } topic)
        {
            query = query.Where(x => x.q.TopicIds.Contains(topic));
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var text = filter.Search.Trim();
            var number = ReferenceNumber(text);
            var pattern = $"%{text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            query = query.Where(x => EF.Functions.ILike(x.v.Stem, pattern, "\\") || (number != null && x.q.Number == number));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query.OrderByDescending(x => x.q.UpdatedAt).ThenByDescending(x => x.q.Number).Skip(page.Skip).Take(page.Size)
            .Select(x => new { x.q.Id, x.q.Number, x.v.Type, x.v.Stem, x.v.Marks, x.v.Difficulty, x.q.Status, x.q.AuthorUserId, x.q.Grades, x.q.SubjectCodes, x.q.UpdatedAt })
            .ToListAsync(cancellationToken);
        var authors = rows.Select(r => r.AuthorUserId).Distinct().ToList();
        var names = await db.Set<User>().AsNoTracking().Where(u => authors.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
        var items = rows.Select(r => new QuestionSummary(
            r.Id, $"Q{r.Number:D6}", r.Type, r.Stem.Length > SummaryStemLength ? r.Stem[..SummaryStemLength] + "…" : r.Stem, r.Marks, r.Difficulty, r.Status,
            new ResourceAuthor(r.AuthorUserId, names.GetValueOrDefault(r.AuthorUserId, string.Empty)), r.Grades.ToList(), r.SubjectCodes.ToList(), r.UpdatedAt)).ToList();
        return new PagedResult<QuestionSummary>(items, page.Page, page.Size, total);
    }

    /// <summary>"Q000042", "q42" or "42" find question 42.</summary>
    private static int? ReferenceNumber(string text)
    {
        var digits = text.StartsWith('Q') || text.StartsWith('q') ? text[1..] : text;
        return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }
}

internal sealed class QuestionConfiguration : IEntityTypeConfiguration<Question>
{
    public void Configure(EntityTypeBuilder<Question> builder)
    {
        builder.ToTable("questions", Schemas.Assessment);
        builder.HasKey(q => q.Id);
        builder.Property(q => q.Number).UseIdentityByDefaultColumn().ValueGeneratedOnAdd();
        builder.HasIndex(q => q.Number).IsUnique();
        builder.Ignore(q => q.Reference);
        builder.Ignore(q => q.Current);
        builder.Property(q => q.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(q => q.AuthorUserId);
        builder.HasIndex(q => new { q.Status, q.UpdatedAt });
        builder.PrimitiveCollection(q => q.Grades).HasField("_grades").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("grades");
        builder.PrimitiveCollection(q => q.SubjectCodes).HasField("_subjectCodes").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("subject_codes");
        builder.PrimitiveCollection(q => q.TopicIds).HasField("_topicIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("topic_ids");
        builder.PrimitiveCollection(q => q.ObjectiveIds).HasField("_objectiveIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("objective_ids");
        builder.PrimitiveCollection(q => q.Tags).HasField("_tags").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("tags");
        builder.HasMany(q => q.Versions).WithOne().HasForeignKey(v => v.QuestionId).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(q => q.Versions).HasField("_versions").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class QuestionVersionConfiguration : IEntityTypeConfiguration<QuestionVersion>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<QuestionVersion> builder)
    {
        builder.ToTable("question_versions", Schemas.Assessment);
        builder.HasKey(v => v.Id);
        builder.HasIndex(v => new { v.QuestionId, v.Number }).IsUnique();
        builder.Property(v => v.Type).HasConversion<string>().HasMaxLength(30);
        builder.Property(v => v.Difficulty).HasConversion<string>().HasMaxLength(20);
        builder.Property(v => v.Stem).HasMaxLength(QuestionRules.MaxStemLength);
        builder.Property(v => v.Explanation).HasMaxLength(QuestionRules.MaxTextLength);
        builder.Property(v => v.GradingGuide).HasMaxLength(QuestionRules.MaxTextLength);

        // The answer key is one document per version: options, pairs or items with their server-given IDs.
        builder.Property(v => v.Key)
            .HasColumnName("answer_key")
            .HasColumnType("jsonb")
            .HasConversion(
                key => JsonSerializer.Serialize(key, Json),
                text => JsonSerializer.Deserialize<AnswerKey>(text, Json) ?? AnswerKey.Empty,
                new ValueComparer<AnswerKey>(
                    (a, b) => JsonSerializer.Serialize(a, Json) == JsonSerializer.Serialize(b, Json),
                    key => JsonSerializer.Serialize(key, Json).GetHashCode(StringComparison.Ordinal),
                    key => JsonSerializer.Deserialize<AnswerKey>(JsonSerializer.Serialize(key, Json), Json)!));
    }
}
