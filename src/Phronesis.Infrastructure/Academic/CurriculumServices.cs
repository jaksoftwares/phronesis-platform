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
    private long _version;

    public long Version => Interlocked.Read(ref _version);

    public async Task<CurriculumSnapshot> CurrentAsync(CancellationToken cancellationToken) =>
        (await cache.GetOrCreateAsync(CacheKey, async entry =>
        {
            // A safety net for changes made on another instance; changes here invalidate at once.
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            return await LoadAsync(db, cancellationToken);
        }))!;

    public void Invalidate()
    {
        Interlocked.Increment(ref _version);
        cache.Remove(CacheKey);
    }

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
        builder.Property(o => o.Source).HasMaxLength(GradeSubject.MaxSourceLength);
    }
}

internal sealed class EfCurriculumRepository(PhronesisDbContext db) : ICurriculumRepository
{
    public Task<CurriculumEntity?> FindCurriculumAsync(CancellationToken cancellationToken) =>
        db.Set<CurriculumEntity>().OrderBy(c => c.SortOrder).FirstOrDefaultAsync(cancellationToken);

    public Task<EducationLevel?> FindLevelAsync(string code, CancellationToken cancellationToken) =>
        db.Set<EducationLevel>().SingleOrDefaultAsync(l => l.Code == code, cancellationToken);

    public Task<Grade?> FindGradeAsync(int number, CancellationToken cancellationToken) =>
        db.Set<Grade>().SingleOrDefaultAsync(g => g.Number == number, cancellationToken);

    public Task<Subject?> FindSubjectAsync(string code, CancellationToken cancellationToken) =>
        db.Set<Subject>().SingleOrDefaultAsync(s => s.Code == code, cancellationToken);

    public Task<Subject?> FindSubjectByIdAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Subject>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<GradeSubject?> FindOfferingAsync(Guid gradeId, Guid subjectId, CancellationToken cancellationToken) =>
        db.Set<GradeSubject>().SingleOrDefaultAsync(o => o.GradeId == gradeId && o.SubjectId == subjectId, cancellationToken);

    public Task<GradeSubject?> FindOfferingByIdAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<GradeSubject>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    public Task<Strand?> FindStrandAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Strand>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<SubStrand?> FindSubStrandAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<SubStrand>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<LearningOutcome?> FindOutcomeAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<LearningOutcome>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    public async Task<IReadOnlyList<EducationLevel>> LevelsAsync(CancellationToken cancellationToken) =>
        await db.Set<EducationLevel>().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Grade>> GradesAsync(CancellationToken cancellationToken) =>
        await db.Set<Grade>().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Subject>> SubjectsAsync(CancellationToken cancellationToken) =>
        await db.Set<Subject>().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Strand>> StrandsAsync(Guid offeringId, CancellationToken cancellationToken) =>
        await db.Set<Strand>().Where(s => s.OfferingId == offeringId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SubStrand>> SubStrandsAsync(Guid strandId, CancellationToken cancellationToken) =>
        await db.Set<SubStrand>().Where(s => s.StrandId == strandId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<LearningOutcome>> OutcomesAsync(Guid subStrandId, CancellationToken cancellationToken) =>
        await db.Set<LearningOutcome>().Where(o => o.SubStrandId == subStrandId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SubStrand>> SubStrandsOfSubjectAsync(Guid subjectId, CancellationToken cancellationToken) =>
        await (from sub in db.Set<SubStrand>()
               join strand in db.Set<Strand>() on sub.StrandId equals strand.Id
               join offering in db.Set<GradeSubject>() on strand.OfferingId equals offering.Id
               where offering.SubjectId == subjectId
               select sub).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<(SubStrand Sub, int Grade)>> SubStrandsWithGradeAsync(Guid subjectId, CancellationToken cancellationToken) =>
        (await (from sub in db.Set<SubStrand>()
                join strand in db.Set<Strand>() on sub.StrandId equals strand.Id
                join offering in db.Set<GradeSubject>() on strand.OfferingId equals offering.Id
                join grade in db.Set<Grade>() on offering.GradeId equals grade.Id
                where offering.SubjectId == subjectId
                select new { Sub = sub, grade.Number }).ToListAsync(cancellationToken))
        .Select(x => (x.Sub, x.Number)).ToList();

    public async Task<IReadOnlyList<CurriculumVersion>> VersionsAsync(CancellationToken cancellationToken) =>
        await db.Set<CurriculumVersion>().ToListAsync(cancellationToken);

    public void Add(Domain.Common.AggregateRoot item) => db.Add(item);
}

/// <summary>
/// Outlines for browsing (open items only) are cached per grade and subject until the curriculum changes;
/// editing reads (archived included) and the staff overview are always fresh.
/// </summary>
internal sealed class EfCurriculumReader(PhronesisDbContext db, IMemoryCache cache, ICurriculumCatalogue catalogue) : ICurriculumReader
{
    public async Task<SubjectOutline?> OutlineAsync(int grade, string subjectCode, bool includeArchived, CancellationToken cancellationToken)
    {
        if (includeArchived)
        {
            return await LoadOutlineAsync(grade, subjectCode, includeArchived: true, cancellationToken);
        }

        var key = $"curriculum:outline:{catalogue.Version}:{grade}:{subjectCode}";
        return await cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            return await LoadOutlineAsync(grade, subjectCode, includeArchived: false, cancellationToken);
        });
    }

    private async Task<SubjectOutline?> LoadOutlineAsync(int gradeNumber, string subjectCode, bool includeArchived, CancellationToken cancellationToken)
    {
        var grade = await db.Set<Grade>().AsNoTracking().SingleOrDefaultAsync(g => g.Number == gradeNumber, cancellationToken);
        var subject = await db.Set<Subject>().AsNoTracking().SingleOrDefaultAsync(s => s.Code == subjectCode, cancellationToken);
        if (grade is null || subject is null)
        {
            return null;
        }

        var offering = await db.Set<GradeSubject>().AsNoTracking().SingleOrDefaultAsync(o => o.GradeId == grade.Id && o.SubjectId == subject.Id, cancellationToken);
        if (offering is null)
        {
            return null;
        }

        // Everything for this subject in every grade: prerequisites may point to another grade.
        var rows = await (from sub in db.Set<SubStrand>().AsNoTracking()
                          join strand in db.Set<Strand>().AsNoTracking() on sub.StrandId equals strand.Id
                          join o in db.Set<GradeSubject>().AsNoTracking() on strand.OfferingId equals o.Id
                          join g in db.Set<Grade>().AsNoTracking() on o.GradeId equals g.Id
                          where o.SubjectId == subject.Id
                          select new { Sub = sub, GradeNumber = g.Number }).ToListAsync(cancellationToken);
        var refs = rows.ToDictionary(r => r.Sub.Id, r => new PrerequisiteRef(r.Sub.Id, r.GradeNumber, r.Sub.Number, r.Sub.Name));

        var strands = await db.Set<Strand>().AsNoTracking().Where(s => s.OfferingId == offering.Id && (includeArchived || !s.IsArchived))
            .OrderBy(s => s.SortOrder).ToListAsync(cancellationToken);
        var strandIds = strands.Select(s => s.Id).ToList();
        var subs = await db.Set<SubStrand>().AsNoTracking().Where(s => strandIds.Contains(s.StrandId) && (includeArchived || !s.IsArchived))
            .OrderBy(s => s.SortOrder).ToListAsync(cancellationToken);
        var subIds = subs.Select(s => s.Id).ToList();
        var outcomes = await db.Set<LearningOutcome>().AsNoTracking().Where(o => subIds.Contains(o.SubStrandId) && (includeArchived || !o.IsArchived))
            .OrderBy(o => o.SortOrder).ToListAsync(cancellationToken);

        return new SubjectOutline(
            offering.Id,
            grade.Number,
            grade.Name,
            subject.Code,
            subject.Name,
            !offering.IsArchived && !grade.IsArchived && !subject.IsArchived,
            strands.Select(st => new StrandNode(
                st.Id, st.Number, st.Name, st.IsArchived,
                subs.Where(x => x.StrandId == st.Id).Select(x => new SubStrandNode(
                    x.Id, x.Number, x.Name, x.Lessons, x.IsArchived,
                    x.Prerequisites.Where(refs.ContainsKey).Select(id => refs[id]).ToList(),
                    outcomes.Where(o => o.SubStrandId == x.Id).Select(o => new OutcomeNode(o.Id, o.Text, o.IsArchived)).ToList())).ToList())).ToList(),
            offering.Source);
    }

    public async Task<CurriculumOverview> OverviewAsync(CancellationToken cancellationToken)
    {
        var curriculum = await db.Set<CurriculumEntity>().AsNoTracking().OrderBy(c => c.SortOrder).FirstOrDefaultAsync(cancellationToken);
        var levels = await db.Set<EducationLevel>().AsNoTracking().OrderBy(l => l.SortOrder).ToListAsync(cancellationToken);
        var grades = await db.Set<Grade>().AsNoTracking().OrderBy(g => g.SortOrder).ThenBy(g => g.Number).ToListAsync(cancellationToken);
        var subjects = await db.Set<Subject>().AsNoTracking().OrderBy(s => s.SortOrder).ToListAsync(cancellationToken);
        var offerings = await db.Set<GradeSubject>().AsNoTracking().ToListAsync(cancellationToken);
        var strandCounts = await db.Set<Strand>().AsNoTracking().GroupBy(s => s.OfferingId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var levelCode = levels.ToDictionary(l => l.Id, l => l.Code);
        var subjectById = subjects.ToDictionary(s => s.Id);

        return new CurriculumOverview(
            curriculum?.Name ?? string.Empty,
            levels.Select(l => new LevelItem(l.Code, l.Name, l.SortOrder, l.IsArchived)).ToList(),
            grades.Select(g => new GradeItem(
                g.Number, g.Name, levelCode.GetValueOrDefault(g.LevelId, string.Empty), g.SortOrder, g.IsArchived,
                offerings.Where(o => o.GradeId == g.Id && subjectById.ContainsKey(o.SubjectId))
                    .OrderBy(o => subjectById[o.SubjectId].SortOrder)
                    .Select(o => new OfferingItem(subjectById[o.SubjectId].Code, o.IsArchived, strandCounts.GetValueOrDefault(o.Id))).ToList())).ToList(),
            subjects.Select(s => new SubjectItem(s.Code, s.Name, s.SortOrder, s.IsArchived)).ToList());
    }
}

internal sealed class StrandConfiguration : IEntityTypeConfiguration<Strand>
{
    public void Configure(EntityTypeBuilder<Strand> builder)
    {
        builder.ToTable("strands", Schemas.Academic);
        builder.HasKey(s => s.Id);
        builder.HasOne<GradeSubject>().WithMany().HasForeignKey(s => s.OfferingId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(s => s.Number).HasMaxLength(10);
        builder.HasIndex(s => new { s.OfferingId, s.Number }).IsUnique();
        builder.Property(s => s.Name).HasMaxLength(CurriculumRules.MaxNameLength);
    }
}

internal sealed class SubStrandConfiguration : IEntityTypeConfiguration<SubStrand>
{
    public void Configure(EntityTypeBuilder<SubStrand> builder)
    {
        builder.ToTable("sub_strands", Schemas.Academic);
        builder.HasKey(s => s.Id);
        builder.HasOne<Strand>().WithMany().HasForeignKey(s => s.StrandId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(s => s.Number).HasMaxLength(10);
        builder.HasIndex(s => new { s.StrandId, s.Number }).IsUnique();
        builder.Property(s => s.Name).HasMaxLength(CurriculumRules.MaxNameLength);
        builder.PrimitiveCollection(s => s.Prerequisites).HasField("_prerequisites").UsePropertyAccessMode(PropertyAccessMode.Field)
            .HasColumnName("prerequisites");
    }
}

internal sealed class LearningOutcomeConfiguration : IEntityTypeConfiguration<LearningOutcome>
{
    public void Configure(EntityTypeBuilder<LearningOutcome> builder)
    {
        builder.ToTable("learning_outcomes", Schemas.Academic);
        builder.HasKey(o => o.Id);
        builder.HasOne<SubStrand>().WithMany().HasForeignKey(o => o.SubStrandId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(o => o.Text).HasMaxLength(LearningOutcome.MaxTextLength);
        builder.HasIndex(o => o.SubStrandId);
    }
}
