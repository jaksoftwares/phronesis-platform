using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Application.Academic;
using Phronesis.Domain.Academic;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using CurriculumEntity = Phronesis.Domain.Academic.Curriculum;

namespace Phronesis.Infrastructure.Academic;

/// <summary>Reads the whole curriculum once and keeps it in memory until a change invalidates it.</summary>
internal sealed class CachedCurriculumCatalogue(IMemoryCache cache, IServiceScopeFactory scopes) : ICurriculumCatalogue
{
    private const string CacheKey = "curriculum:snapshot";

    public async Task<CurriculumSnapshot> CurrentAsync(CancellationToken cancellationToken) =>
        (await cache.GetOrCreateAsync(CacheKey, async entry =>
        {
            // A safety net for changes made on another instance; changes here invalidate at once.
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            return await LoadAsync(db, cancellationToken);
        }))!;

    public void Invalidate() => cache.Remove(CacheKey);

    private static async Task<CurriculumSnapshot> LoadAsync(PhronesisDbContext db, CancellationToken cancellationToken)
    {
        var levels = await db.Set<EducationLevel>().AsNoTracking().ToListAsync(cancellationToken);
        var grades = await db.Set<Grade>().AsNoTracking().ToListAsync(cancellationToken);
        var subjects = await db.Set<Subject>().AsNoTracking().ToListAsync(cancellationToken);
        var offerings = await db.Set<GradeSubject>().AsNoTracking().Where(o => !o.IsArchived).ToListAsync(cancellationToken);

        var levelCode = levels.ToDictionary(l => l.Id, l => l.Code);
        var gradeNumber = grades.ToDictionary(g => g.Id, g => g.Number);
        var subjectById = subjects.ToDictionary(s => s.Id);

        return new CurriculumSnapshot(
            levels.Select(l => new CatalogueLevel(l.Code, l.Name, l.SortOrder, l.IsArchived)),
            grades.Select(g => new CatalogueGrade(
                g.Number, g.Name, levelCode.GetValueOrDefault(g.LevelId, string.Empty), g.SortOrder, g.IsArchived,
                offerings.Where(o => o.GradeId == g.Id && subjectById.ContainsKey(o.SubjectId))
                    .Select(o => subjectById[o.SubjectId])
                    .OrderBy(s => s.SortOrder).ThenBy(s => s.Name, StringComparer.Ordinal)
                    .Select(s => s.Code).ToList())),
            subjects.Select(s => new CatalogueSubject(
                s.Code, s.Name, s.SortOrder, s.IsArchived,
                offerings.Where(o => o.SubjectId == s.Id && gradeNumber.ContainsKey(o.GradeId)).Select(o => gradeNumber[o.GradeId]).ToHashSet())));
    }
}

/// <summary>
/// The starting curriculum: Kenya's CBC with Junior School (Grades 7–9) and Senior School (Grades 10–12)
/// and the learning areas used since Phase 3, with the same subject codes (D-021). Runs only on an empty
/// curriculum, so staff edits are never overwritten; the full taxonomy arrives through the import (D-023).
/// </summary>
internal sealed class CurriculumSeeder(PhronesisDbContext db, ICurriculumCatalogue catalogue) : ReferenceDataSeeder
{
    private static readonly int[] Junior = [7, 8, 9];
    private static readonly int[] Senior = [10, 11, 12];
    private static readonly int[] AllGrades = [7, 8, 9, 10, 11, 12];

    private static readonly (string Code, string Name, int[] Grades)[] Subjects =
    [
        ("english", "English", AllGrades),
        ("kiswahili", "Kiswahili", AllGrades),
        ("kenyan_sign_language", "Kenyan Sign Language", AllGrades),
        ("mathematics", "Mathematics", Junior),
        ("integrated_science", "Integrated Science", Junior),
        ("social_studies", "Social Studies", Junior),
        ("pre_technical_studies", "Pre-Technical Studies", Junior),
        ("agriculture_and_nutrition", "Agriculture and Nutrition", Junior),
        ("creative_arts_and_sports", "Creative Arts and Sports", Junior),
        ("christian_religious_education", "Christian Religious Education", AllGrades),
        ("islamic_religious_education", "Islamic Religious Education", AllGrades),
        ("hindu_religious_education", "Hindu Religious Education", AllGrades),
        ("core_mathematics", "Core Mathematics", Senior),
        ("essential_mathematics", "Essential Mathematics", Senior),
        ("community_service_learning", "Community Service Learning", Senior),
        ("physical_education", "Physical Education", Senior),
        ("biology", "Biology", Senior),
        ("chemistry", "Chemistry", Senior),
        ("physics", "Physics", Senior),
        ("computer_studies", "Computer Studies", Senior),
        ("agriculture", "Agriculture", Senior),
        ("business_studies", "Business Studies", Senior),
        ("history_and_citizenship", "History and Citizenship", Senior),
        ("geography", "Geography", Senior),
        ("literature_in_english", "Literature in English", Senior),
        ("fasihi_ya_kiswahili", "Fasihi ya Kiswahili", Senior),
        ("home_science", "Home Science", Senior),
    ];

    public override int Order => 20;

    public override async Task SeedAsync(CancellationToken cancellationToken)
    {
        if (await db.Set<CurriculumEntity>().AnyAsync(cancellationToken))
        {
            return;
        }

        var cbc = CurriculumEntity.Create("cbc", "Competency-Based Curriculum (CBC)", 1).Value;
        var junior = EducationLevel.Create(cbc.Id, "junior_school", "Junior School", 1).Value;
        var senior = EducationLevel.Create(cbc.Id, "senior_school", "Senior School", 2).Value;
        db.AddRange(cbc, junior, senior);

        var grades = AllGrades.ToDictionary(n => n, n => Grade.Create(cbc.Id, n <= 9 ? junior.Id : senior.Id, n, $"Grade {n}", n).Value);
        db.AddRange(grades.Values);

        var order = 0;
        foreach (var (code, name, offeredIn) in Subjects)
        {
            var subject = Subject.Create(cbc.Id, code, name, ++order).Value;
            db.Add(subject);
            db.AddRange(offeredIn.Select(n => GradeSubject.Offer(grades[n].Id, subject.Id)));
        }

        await db.SaveChangesAsync(cancellationToken);
        catalogue.Invalidate();
    }
}

internal sealed class CurriculumConfiguration : IEntityTypeConfiguration<CurriculumEntity>
{
    public void Configure(EntityTypeBuilder<CurriculumEntity> builder)
    {
        builder.ToTable("curricula", Schemas.Academic);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Code).HasMaxLength(CurriculumRules.MaxCodeLength);
        builder.HasIndex(c => c.Code).IsUnique();
        builder.Property(c => c.Name).HasMaxLength(CurriculumRules.MaxNameLength);
    }
}

internal sealed class EducationLevelConfiguration : IEntityTypeConfiguration<EducationLevel>
{
    public void Configure(EntityTypeBuilder<EducationLevel> builder)
    {
        builder.ToTable("education_levels", Schemas.Academic);
        builder.HasKey(l => l.Id);
        builder.HasOne<CurriculumEntity>().WithMany().HasForeignKey(l => l.CurriculumId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(l => l.Code).HasMaxLength(CurriculumRules.MaxCodeLength);
        builder.HasIndex(l => new { l.CurriculumId, l.Code }).IsUnique();
        builder.Property(l => l.Name).HasMaxLength(CurriculumRules.MaxNameLength);
    }
}

internal sealed class GradeConfiguration : IEntityTypeConfiguration<Grade>
{
    public void Configure(EntityTypeBuilder<Grade> builder)
    {
        builder.ToTable("grades", Schemas.Academic);
        builder.HasKey(g => g.Id);
        builder.HasOne<CurriculumEntity>().WithMany().HasForeignKey(g => g.CurriculumId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<EducationLevel>().WithMany().HasForeignKey(g => g.LevelId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(g => new { g.CurriculumId, g.Number }).IsUnique();
        builder.Property(g => g.Name).HasMaxLength(CurriculumRules.MaxNameLength);
    }
}

internal sealed class SubjectConfiguration : IEntityTypeConfiguration<Subject>
{
    public void Configure(EntityTypeBuilder<Subject> builder)
    {
        builder.ToTable("subjects", Schemas.Academic);
        builder.HasKey(s => s.Id);
        builder.HasOne<CurriculumEntity>().WithMany().HasForeignKey(s => s.CurriculumId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(s => s.Code).HasMaxLength(CurriculumRules.MaxCodeLength);
        builder.HasIndex(s => new { s.CurriculumId, s.Code }).IsUnique();
        builder.Property(s => s.Name).HasMaxLength(CurriculumRules.MaxNameLength);
    }
}

internal sealed class GradeSubjectConfiguration : IEntityTypeConfiguration<GradeSubject>
{
    public void Configure(EntityTypeBuilder<GradeSubject> builder)
    {
        builder.ToTable("grade_subjects", Schemas.Academic);
        builder.HasKey(o => o.Id);
        builder.HasOne<Grade>().WithMany().HasForeignKey(o => o.GradeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Subject>().WithMany().HasForeignKey(o => o.SubjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(o => new { o.GradeId, o.SubjectId }).IsUnique();
    }
}
