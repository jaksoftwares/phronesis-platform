using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Assessments;
using Phronesis.Application.Content;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Content;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Assessments;

internal sealed class EfAssessmentRepository(PhronesisDbContext db) : IAssessmentRepository
{
    public void Add(Assessment assessment) => db.Add(assessment);

    public Task<Assessment?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Assessment>().Include(a => a.Versions).SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Question>> QuestionsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var list = ids.ToList();
        return list.Count == 0 ? [] : await db.Set<Question>().Include(q => q.Versions).Where(q => list.Contains(q.Id)).ToListAsync(cancellationToken);
    }
}

internal sealed class EfAssessmentReader(PhronesisDbContext db) : IAssessmentReader
{
    private const int SummaryStemLength = 200;

    public async Task<AssessmentDetail?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var assessment = await db.Set<Assessment>().AsNoTracking().Include(a => a.Versions).SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (assessment is null)
        {
            return null;
        }

        var resource = await db.Set<Resource>().AsNoTracking().Where(r => r.Id == assessment.ResourceId)
            .Select(r => new { r.Number, r.Title, r.Status }).SingleAsync(cancellationToken);
        var name = await db.Set<User>().AsNoTracking().Where(u => u.Id == assessment.AuthorUserId).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken);
        var ids = assessment.QuestionIds.ToList();
        var questions = (await db.Set<Question>().AsNoTracking().Include(q => q.Versions).Where(q => ids.Contains(q.Id)).ToListAsync(cancellationToken))
            .ToDictionary(q => q.Id);
        var views = ids.Where(questions.ContainsKey).Select(i => questions[i]).Select(q => new AssessmentQuestionView(
            q.Id, q.Reference, q.Current.Type, Shorten(q.Current.Stem), q.Current.Marks, q.Current.Difficulty, q.Status, q.Current.Number)).ToList();

        return new AssessmentDetail(
            assessment.Id,
            assessment.Reference,
            assessment.Kind,
            assessment.ResourceId,
            $"R{resource.Number:D6}",
            resource.Title,
            resource.Status,
            new ResourceAuthor(assessment.AuthorUserId, name ?? string.Empty),
            assessment.Instructions,
            assessment.Settings,
            views,
            views.Sum(v => v.Marks),
            assessment.Versions.OrderBy(v => v.Number).Select(v => new AssessmentVersionSummary(v.Number, v.Items.Count, v.TotalMarks, v.CreatedAt)).ToList());
    }

    public async Task<AssessmentVersionView?> GetVersionAsync(Guid id, int version, CancellationToken cancellationToken)
    {
        var assessment = await db.Set<Assessment>().AsNoTracking().Include(a => a.Versions).SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        var frozen = assessment?.Versions.FirstOrDefault(v => v.Number == version);
        if (assessment is null || frozen is null)
        {
            return null;
        }

        var ids = frozen.Items.Select(i => i.QuestionId).ToList();
        var questions = (await db.Set<Question>().AsNoTracking().Include(q => q.Versions).Where(q => ids.Contains(q.Id)).ToListAsync(cancellationToken))
            .ToDictionary(q => q.Id);
        var views = frozen.Items.Select(item =>
        {
            var question = questions[item.QuestionId];
            var v = question.Versions.Single(x => x.Number == item.QuestionVersion);
            return new FrozenQuestionView(item.QuestionId, question.Reference, item.Marks,
                new QuestionContentView(v.Number, v.Type, v.Stem, v.Marks, v.Difficulty, v.Explanation, v.GradingGuide, v.Key, v.IsLocked));
        }).ToList();
        return new AssessmentVersionView(assessment.Id, frozen.Number, assessment.Kind, frozen.Instructions, frozen.Settings, frozen.TotalMarks, views);
    }

    private static string Shorten(string stem) => stem.Length > SummaryStemLength ? stem[..SummaryStemLength] + "…" : stem;
}

/// <summary>Stores small value documents (settings, frozen items) as JSON.</summary>
internal static class JsonColumn
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static PropertyBuilder<T> AsJson<T>(this PropertyBuilder<T> property, string column, T empty)
        where T : class =>
        property.HasColumnName(column).HasColumnType("jsonb").HasConversion(
            value => JsonSerializer.Serialize(value, Options),
            text => JsonSerializer.Deserialize<T>(text, Options) ?? empty,
            new ValueComparer<T>(
                (a, b) => JsonSerializer.Serialize(a, Options) == JsonSerializer.Serialize(b, Options),
                value => JsonSerializer.Serialize(value, Options).GetHashCode(StringComparison.Ordinal),
                value => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!));
}

internal sealed class AssessmentConfiguration : IEntityTypeConfiguration<Assessment>
{
    public void Configure(EntityTypeBuilder<Assessment> builder)
    {
        builder.ToTable("assessments", Schemas.Assessment);
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Number).UseIdentityByDefaultColumn().ValueGeneratedOnAdd();
        builder.HasIndex(a => a.Number).IsUnique();
        builder.HasIndex(a => a.ResourceId).IsUnique();
        builder.HasIndex(a => a.AuthorUserId);
        builder.Ignore(a => a.Reference);
        builder.Property(a => a.Kind).HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.Instructions).HasMaxLength(Assessment.MaxInstructionsLength);
        builder.Property(a => a.Settings).AsJson("settings", AssessmentSettings.DefaultFor(AssessmentKind.TopicalExercise));
        builder.PrimitiveCollection(a => a.QuestionIds).HasField("_questionIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("question_ids");
        builder.HasMany(a => a.Versions).WithOne().HasForeignKey(v => v.AssessmentId).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(a => a.Versions).HasField("_versions").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class AssessmentVersionConfiguration : IEntityTypeConfiguration<AssessmentVersion>
{
    public void Configure(EntityTypeBuilder<AssessmentVersion> builder)
    {
        builder.ToTable("assessment_versions", Schemas.Assessment);
        builder.HasKey(v => v.Id);
        builder.HasIndex(v => new { v.AssessmentId, v.Number }).IsUnique();
        builder.Property(v => v.Instructions).HasMaxLength(Assessment.MaxInstructionsLength);
        builder.Property(v => v.Settings).AsJson("settings", AssessmentSettings.DefaultFor(AssessmentKind.TopicalExercise));
        builder.Property<List<AssessmentItem>>("_items").AsJson("items", []);
        builder.Ignore(v => v.Items);
    }
}
