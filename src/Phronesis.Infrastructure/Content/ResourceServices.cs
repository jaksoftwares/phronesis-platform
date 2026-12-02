using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Content;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Content;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Content;

internal sealed class EfResourceRepository(PhronesisDbContext db) : IResourceRepository
{
    public void Add(Resource resource) => db.Add(resource);

    public Task<Resource?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Resource>().Include(r => r.Versions).SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
}

/// <summary>Reads the curriculum's tables to check where sub-strands and learning outcomes sit.</summary>
internal sealed class EfClassificationLookup(PhronesisDbContext db) : IClassificationLookup
{
    public async Task<IReadOnlyList<TopicPlace>> TopicsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await (from sub in db.Set<SubStrand>()
               join strand in db.Set<Strand>() on sub.StrandId equals strand.Id
               join offering in db.Set<GradeSubject>() on strand.OfferingId equals offering.Id
               join grade in db.Set<Grade>() on offering.GradeId equals grade.Id
               join subject in db.Set<Subject>() on offering.SubjectId equals subject.Id
               where ids.Contains(sub.Id)
               select new TopicPlace(sub.Id, grade.Number, subject.Code,
                   sub.IsArchived || strand.IsArchived || offering.IsArchived || grade.IsArchived || subject.IsArchived))
            .AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ObjectivePlace>> ObjectivesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await db.Set<LearningOutcome>().AsNoTracking().Where(o => ids.Contains(o.Id))
            .Select(o => new ObjectivePlace(o.Id, o.SubStrandId, o.IsArchived)).ToListAsync(cancellationToken);
}

internal sealed class EfResourceReader(PhronesisDbContext db, ICurriculumCatalogue catalogue) : IResourceReader
{
    public async Task<ResourceDetail?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var resource = await db.Set<Resource>().AsNoTracking().Include(r => r.Versions).SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (resource is null)
        {
            return null;
        }

        var names = await AuthorNamesAsync([resource.AuthorUserId], cancellationToken);
        var snapshot = await catalogue.CurrentAsync(cancellationToken);
        var topicIds = resource.TopicIds.ToList();
        var topics = await (from sub in db.Set<SubStrand>()
                            join strand in db.Set<Strand>() on sub.StrandId equals strand.Id
                            join offering in db.Set<GradeSubject>() on strand.OfferingId equals offering.Id
                            join grade in db.Set<Grade>() on offering.GradeId equals grade.Id
                            join subject in db.Set<Subject>() on offering.SubjectId equals subject.Id
                            where topicIds.Contains(sub.Id)
                            select new ClassifiedTopic(sub.Id, grade.Number, subject.Code, sub.Number, sub.Name))
            .AsNoTracking().ToListAsync(cancellationToken);
        var objectiveIds = resource.ObjectiveIds.ToList();
        var objectives = await db.Set<LearningOutcome>().AsNoTracking().Where(o => objectiveIds.Contains(o.Id))
            .Select(o => new ClassifiedObjective(o.Id, o.SubStrandId, o.Text)).ToListAsync(cancellationToken);

        // Kept in the order the resource lists them.
        var topicOrder = topicIds.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        var objectiveOrder = objectiveIds.Select((o, i) => (o, i)).ToDictionary(x => x.o, x => x.i);
        var classification = new ResourceClassification(
            resource.Grades,
            resource.SubjectCodes.Select(c => new ClassifiedSubject(c, snapshot.FindSubject(c)?.Name ?? c)).ToList(),
            topics.OrderBy(t => topicOrder[t.Id]).ToList(),
            objectives.OrderBy(o => objectiveOrder[o.Id]).ToList(),
            resource.Tags);

        return new ResourceDetail(
            resource.Id,
            resource.Reference,
            resource.Type,
            resource.Title,
            resource.Description,
            resource.Status,
            new ResourceAuthor(resource.AuthorUserId, names.GetValueOrDefault(resource.AuthorUserId, string.Empty)),
            new ResourceLicenceView(resource.LicenceType, resource.RightsHolder, resource.LicenceReference, resource.LicenceExpiresOn),
            classification,
            resource.Versions.OrderBy(v => v.Number).Select(v => new ResourceVersionView(v.Number, v.ChangeNote, v.CreatedAt)).ToList(),
            resource.CreatedAt,
            resource.UpdatedAt);
    }

    public async Task<PagedResult<ResourceSummary>> ListAsync(ResourceFilter filter, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Resource>().AsNoTracking();
        if (filter.AuthorUserId is { } author)
        {
            query = query.Where(r => r.AuthorUserId == author);
        }

        if (filter.Status is { } status)
        {
            query = query.Where(r => r.Status == status);
        }

        if (filter.Type is { } type)
        {
            query = query.Where(r => r.Type == type);
        }

        if (filter.Grade is { } grade)
        {
            query = query.Where(r => r.Grades.Contains(grade));
        }

        if (!string.IsNullOrWhiteSpace(filter.SubjectCode))
        {
            var code = filter.SubjectCode.Trim();
            query = query.Where(r => r.SubjectCodes.Contains(code));
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var text = filter.Search.Trim();
            var number = ReferenceNumber(text);
            var pattern = $"%{EscapeLike(text)}%";
            query = query.Where(r => EF.Functions.ILike(r.Title, pattern, "\\") || (number != null && r.Number == number));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query.OrderByDescending(r => r.UpdatedAt).ThenByDescending(r => r.Number).Skip(page.Skip).Take(page.Size)
            .Select(r => new { r.Id, r.Number, r.Type, r.Title, r.Status, r.AuthorUserId, r.Grades, r.SubjectCodes, r.UpdatedAt })
            .ToListAsync(cancellationToken);
        var names = await AuthorNamesAsync(rows.Select(r => r.AuthorUserId).Distinct().ToList(), cancellationToken);
        var items = rows.Select(r => new ResourceSummary(
            r.Id, $"R{r.Number:D6}", r.Type, r.Title, r.Status, new ResourceAuthor(r.AuthorUserId, names.GetValueOrDefault(r.AuthorUserId, string.Empty)),
            r.Grades.ToList(), r.SubjectCodes.ToList(), r.UpdatedAt)).ToList();
        return new PagedResult<ResourceSummary>(items, page.Page, page.Size, total);
    }

    private async Task<Dictionary<Guid, string>> AuthorNamesAsync(List<Guid> ids, CancellationToken cancellationToken) =>
        await db.Set<User>().AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);

    /// <summary>"R000042", "r42" or "42" find resource 42.</summary>
    private static int? ReferenceNumber(string text)
    {
        var digits = text.StartsWith('R') || text.StartsWith('r') ? text[1..] : text;
        return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    private static string EscapeLike(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

internal sealed class ResourceConfiguration : IEntityTypeConfiguration<Resource>
{
    public void Configure(EntityTypeBuilder<Resource> builder)
    {
        builder.ToTable("resources", Schemas.Content);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Number).UseIdentityByDefaultColumn().ValueGeneratedOnAdd();
        builder.HasIndex(r => r.Number).IsUnique();
        builder.Ignore(r => r.Reference);
        builder.Ignore(r => r.Licence);
        builder.Ignore(r => r.IsEditable);
        builder.Property(r => r.Type).HasConversion<string>().HasMaxLength(30);
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(r => r.LicenceType).HasConversion<string>().HasMaxLength(30);
        builder.Property(r => r.Title).HasMaxLength(Resource.MaxTitleLength);
        builder.Property(r => r.Description).HasMaxLength(Resource.MaxDescriptionLength);
        builder.Property(r => r.RightsHolder).HasMaxLength(ResourceLicence.MaxRightsHolderLength);
        builder.Property(r => r.LicenceReference).HasMaxLength(ResourceLicence.MaxReferenceLength);
        builder.HasIndex(r => r.AuthorUserId);
        builder.HasIndex(r => new { r.Status, r.UpdatedAt });
        builder.PrimitiveCollection(r => r.Grades).HasField("_grades").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("grades");
        builder.PrimitiveCollection(r => r.SubjectCodes).HasField("_subjectCodes").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("subject_codes");
        builder.PrimitiveCollection(r => r.TopicIds).HasField("_topicIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("topic_ids");
        builder.PrimitiveCollection(r => r.ObjectiveIds).HasField("_objectiveIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("objective_ids");
        builder.PrimitiveCollection(r => r.Tags).HasField("_tags").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("tags");
        builder.HasMany(r => r.Versions).WithOne().HasForeignKey(v => v.ResourceId).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(r => r.Versions).HasField("_versions").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class ResourceVersionConfiguration : IEntityTypeConfiguration<ResourceVersion>
{
    public void Configure(EntityTypeBuilder<ResourceVersion> builder)
    {
        builder.ToTable("resource_versions", Schemas.Content);
        builder.HasKey(v => v.Id);
        builder.HasIndex(v => new { v.ResourceId, v.Number }).IsUnique();
        builder.Property(v => v.ChangeNote).HasMaxLength(ResourceVersion.MaxChangeNoteLength);
    }
}
