using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

    public void Add(ResourceFileAccess access) => db.Add(access);

    public void Add(ResourceContribution contribution) => db.Add(contribution);

    public Task<Resource?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Resource>().Include(r => r.Versions).Include(r => r.Comments).Include(r => r.CoAuthors).AsSplitQuery().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Resource>> WithVideosInProgressAsync(CancellationToken cancellationToken)
    {
        VideoState?[] busy = [VideoState.Uploading, VideoState.Processing];
        return await db.Set<Resource>().Include(r => r.Versions).AsSplitQuery()
            .Where(r => r.Versions.Any(v => busy.Contains(v.VideoState) || busy.Contains(v.PreviewVideoState)))
            .Take(200)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Resource>> DueForPublishingAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Set<Resource>().Include(r => r.Versions).AsSplitQuery()
            .Where(r => r.Status == ResourceStatus.Scheduled && r.Versions.Any(v => v.Status == VersionStatus.Scheduled && v.ScheduledFor <= now))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> FreeSampleTopicsAsync(IReadOnlyCollection<Guid> topicIds, Guid exceptResourceId, CancellationToken cancellationToken)
    {
        var ids = topicIds.ToList();
        var others = await db.Set<Resource>().AsNoTracking().Include(r => r.Versions).AsSplitQuery()
            .Where(r => r.Id != exceptResourceId && r.Access == AccessLevel.Free && r.Status != ResourceStatus.Archived)
            .Where(r => r.TopicIds.Any(t => ids.Contains(t)) || r.Versions.Any(v => v.Number == r.PublishedVersion && v.TopicIds.Any(t => ids.Contains(t))))
            .ToListAsync(cancellationToken);
        return others.SelectMany(r => r.LiveTopicIds.Concat(r.TopicIds)).Where(ids.Contains).Distinct().ToList();
    }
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

    public async Task<IReadOnlyList<ClassifiedTopic>> TopicNamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await (from sub in db.Set<SubStrand>()
               join strand in db.Set<Strand>() on sub.StrandId equals strand.Id
               join offering in db.Set<GradeSubject>() on strand.OfferingId equals offering.Id
               join grade in db.Set<Grade>() on offering.GradeId equals grade.Id
               join subject in db.Set<Subject>() on offering.SubjectId equals subject.Id
               where ids.Contains(sub.Id)
               select new ClassifiedTopic(sub.Id, grade.Number, subject.Code, sub.Number, sub.Name))
            .AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ObjectivePlace>> ObjectivesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await db.Set<LearningOutcome>().AsNoTracking().Where(o => ids.Contains(o.Id))
            .Select(o => new ObjectivePlace(o.Id, o.SubStrandId, o.IsArchived)).ToListAsync(cancellationToken);
}

internal sealed class EfResourceReader(PhronesisDbContext db, ICurriculumCatalogue catalogue, IClassificationLookup lookup) : IResourceReader
{
    public async Task<ResourceDetail?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var resource = await db.Set<Resource>().AsNoTracking().Include(r => r.Versions).Include(r => r.Comments).Include(r => r.CoAuthors).AsSplitQuery()
            .SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (resource is null)
        {
            return null;
        }

        var people = resource.Versions.Where(v => v.ReviewerUserId is not null).Select(v => v.ReviewerUserId!.Value)
            .Concat(resource.Comments.Select(c => c.AuthorUserId)).Concat(resource.CoAuthors.Select(c => c.UserId)).Append(resource.AuthorUserId).Distinct().ToList();
        var names = await AuthorNamesAsync(people, cancellationToken);
        ResourcePerson Person(Guid userId) => new(userId, names.GetValueOrDefault(userId, string.Empty));
        var classification = await ClassificationAsync(resource.Grades, resource.SubjectCodes, resource.TopicIds, resource.ObjectiveIds, resource.Tags, cancellationToken);

        return new ResourceDetail(
            resource.Id,
            resource.Reference,
            resource.Type,
            resource.Title,
            resource.Description,
            resource.Status,
            new ResourceAuthor(resource.AuthorUserId, names.GetValueOrDefault(resource.AuthorUserId, string.Empty)),
            new ResourceLicenceView(resource.LicenceType, resource.RightsHolder, resource.LicenceReference, resource.LicenceExpiresOn),
            new ResourceAccessSettings(resource.Access, resource.PreviewPages),
            resource.FeaturedAt,
            resource.Exam,
            resource.MarkingSchemeId is { } schemeId && await db.Set<Resource>().AsNoTracking().Where(r => r.Id == schemeId)
                .Select(r => new { r.Id, r.Number, r.Title }).SingleOrDefaultAsync(cancellationToken) is { } scheme
                ? new MarkingSchemeLink(scheme.Id, $"R{scheme.Number:D6}", scheme.Title)
                : null,
            resource.Evidence is { } evidence ? new RightsEvidenceView(evidence.Name, evidence.UploadedAt) : null,
            classification,
            resource.PublishedVersion,
            resource.Versions.OrderBy(v => v.Number).Select(v => new ResourceVersionView(
                v.Number, v.Status, v.ChangeNote, v.CreatedAt, v.SubmittedAt, v.ReviewerUserId is { } r ? Person(r) : null, v.ReviewStartedAt,
                v.Checks.Order().ToList(), v.DecidedAt, v.ScheduledFor, v.PublishedAt,
                v.File is { } f ? new ResourceFileView(f.Name, f.SizeBytes, f.Pages, v.FileUploadedAt!.Value) : null,
                v.VideoState is { } vs ? new ResourceVideoView(vs, v.VideoSeconds) : null,
                v.PreviewVideoState is { } ps ? new ResourceVideoView(ps, v.PreviewVideoSeconds) : null,
                v.AssessmentVersion)).ToList(),
            resource.Comments.OrderBy(c => c.CreatedAt).Select(c => new ResourceCommentView(
                c.Id, c.VersionNumber, Person(c.AuthorUserId), c.Kind, c.Body, c.ReplyToId, c.CreatedAt)).ToList(),
            resource.CoAuthors.OrderBy(c => c.AddedAt).Select(c => new ResourceCoAuthorView(c.UserId, names.GetValueOrDefault(c.UserId, string.Empty), c.AddedAt)).ToList(),
            resource.CreatedAt,
            resource.UpdatedAt,
            resource.AssessmentId);
    }

    public async Task<PublishedResource?> GetPublishedAsync(Guid id, CancellationToken cancellationToken)
    {
        var resource = await db.Set<Resource>().AsNoTracking().Include(r => r.Versions).Include(r => r.CoAuthors).AsSplitQuery()
            .SingleOrDefaultAsync(r => r.Id == id && r.PublishedVersion != null && r.Status != ResourceStatus.Archived, cancellationToken);
        if (resource is null)
        {
            return null;
        }

        var live = resource.Versions.Single(v => v.Number == resource.PublishedVersion);
        var names = await AuthorNamesAsync([resource.AuthorUserId, .. resource.CoAuthors.Select(c => c.UserId)], cancellationToken);
        var classification = await ClassificationAsync(live.Grades, live.SubjectCodes, live.TopicIds, live.ObjectiveIds, live.Tags, cancellationToken);
        return new PublishedResource(
            resource.Id, resource.Reference, live.Type ?? resource.Type, live.Title ?? resource.Title, live.Description,
            new ResourceAuthor(resource.AuthorUserId, names.GetValueOrDefault(resource.AuthorUserId, string.Empty)),
            resource.CoAuthors.OrderBy(c => c.AddedAt).Select(c => new ResourceAuthor(c.UserId, names.GetValueOrDefault(c.UserId, string.Empty))).ToList(),
            classification, live.Number, live.PublishedAt!.Value, resource.Access, resource.PreviewPages, live.PreviewClipSeconds,
            resource.Exam, resource.MarkingSchemeId is not null);
    }

    private Task<ResourceClassification> ClassificationAsync(
        IReadOnlyList<int> grades, IReadOnlyList<string> subjectCodes, IReadOnlyList<Guid> topicIds, IReadOnlyList<Guid> objectiveIds, IReadOnlyList<string> tags,
        CancellationToken cancellationToken) =>
        ClassificationNames.NameAsync(db, catalogue, lookup, grades, subjectCodes, topicIds, objectiveIds, tags, cancellationToken);

    public async Task<PagedResult<ResourceSummary>> ListAsync(ResourceFilter filter, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Resource>().AsNoTracking();
        if (filter.AuthorUserId is { } author)
        {
            query = query.Where(r => r.AuthorUserId == author || r.CoAuthors.Any(c => c.UserId == author));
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

    public async Task<PagedResult<ReviewQueueItem>> ReviewQueueAsync(Guid? reviewerUserId, PageRequest page, CancellationToken cancellationToken)
    {
        var query = from r in db.Set<Resource>().AsNoTracking()
                    from v in db.Set<ResourceVersion>().AsNoTracking()
                    where v.ResourceId == r.Id && v.Number == db.Set<ResourceVersion>().Where(x => x.ResourceId == r.Id).Max(x => x.Number)
                    select new { r, v };
        query = reviewerUserId is { } reviewer
            ? query.Where(x => x.r.Status == ResourceStatus.InReview && x.v.ReviewerUserId == reviewer)
            : query.Where(x => x.r.Status == ResourceStatus.Submitted || x.r.Status == ResourceStatus.InReview);

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query
            .OrderBy(x => x.r.Status == ResourceStatus.Submitted ? 0 : 1).ThenBy(x => x.v.SubmittedAt)
            .Skip(page.Skip).Take(page.Size)
            .Select(x => new
            {
                x.r.Id, x.r.Number, x.r.Type, Title = x.v.Title ?? x.r.Title, x.r.Status, x.r.AuthorUserId, Version = x.v.Number,
                x.v.Grades, x.v.SubjectCodes, x.v.SubmittedAt, x.v.ReviewerUserId,
            })
            .ToListAsync(cancellationToken);
        var ids = rows.Select(r => r.AuthorUserId).Concat(rows.Where(r => r.ReviewerUserId != null).Select(r => r.ReviewerUserId!.Value)).Distinct().ToList();
        var names = await AuthorNamesAsync(ids, cancellationToken);
        var items = rows.Select(r => new ReviewQueueItem(
            r.Id, $"R{r.Number:D6}", r.Type, r.Title, r.Status, new ResourceAuthor(r.AuthorUserId, names.GetValueOrDefault(r.AuthorUserId, string.Empty)),
            r.Version, r.Grades.ToList(), r.SubjectCodes.ToList(), r.SubmittedAt!.Value,
            r.ReviewerUserId is { } rv ? new ResourcePerson(rv, names.GetValueOrDefault(rv, string.Empty)) : null)).ToList();
        return new PagedResult<ReviewQueueItem>(items, page.Page, page.Size, total);
    }

    private async Task<Dictionary<Guid, string>> AuthorNamesAsync(List<Guid> ids, CancellationToken cancellationToken) =>
        await db.Set<User>().AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);

    /// <summary>"R000042", "r42" or "42" find resource 42.</summary>
    private static int? ReferenceNumber(string text)
    {
        var digits = text.StartsWith('R') || text.StartsWith('r') ? text[1..] : text;
        return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    public async Task<IReadOnlyList<ResourceContributionView>> ContributionsAsync(Guid id, CancellationToken cancellationToken)
    {
        var rows = await db.Set<ResourceContribution>().AsNoTracking().Where(c => c.ResourceId == id)
            .OrderByDescending(c => c.At).ThenByDescending(c => c.Id).Take(500).ToListAsync(cancellationToken);
        var names = await AuthorNamesAsync(rows.Select(r => r.UserId).Distinct().ToList(), cancellationToken);
        return rows.Select(r => new ResourceContributionView(new ResourcePerson(r.UserId, names.GetValueOrDefault(r.UserId, string.Empty)), r.Action, r.Version, r.At)).ToList();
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
        builder.Ignore(r => r.Working);
        builder.Ignore(r => r.LiveTopicIds);
        builder.Property(r => r.Access).HasConversion<string>().HasMaxLength(20);
        builder.Ignore(r => r.Exam);
        builder.Ignore(r => r.Evidence);
        builder.Ignore(r => r.TakedownDetails);
        builder.Property(r => r.TakedownReason).HasMaxLength(ResourceTakedown.MaxReasonLength);
        builder.Property(r => r.TakenDownFrom).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(r => r.TakenDownAt).HasFilter("taken_down_at IS NOT NULL");
        builder.Property(r => r.ExamKind).HasConversion<string>().HasMaxLength(30);
        builder.Property(r => r.ExamSource).HasMaxLength(ExamDetails.MaxSourceLength);
        builder.Property(r => r.RightsEvidenceKey).HasMaxLength(300);
        builder.Property(r => r.RightsEvidenceName).HasMaxLength(ResourceFile.MaxNameLength);
        builder.Property(r => r.RightsEvidenceContentType).HasMaxLength(100);
        builder.HasOne<Resource>().WithMany().HasForeignKey(r => r.MarkingSchemeId).OnDelete(DeleteBehavior.Restrict);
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
        builder.HasMany(r => r.Comments).WithOne().HasForeignKey(c => c.ResourceId).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(r => r.Comments).HasField("_comments").UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasMany(r => r.CoAuthors).WithOne().HasForeignKey(c => c.ResourceId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(r => r.CoAuthors).HasField("_coAuthors").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class ResourceCoAuthorConfiguration : IEntityTypeConfiguration<ResourceCoAuthor>
{
    public void Configure(EntityTypeBuilder<ResourceCoAuthor> builder)
    {
        builder.ToTable("resource_co_authors", Schemas.Content);
        builder.HasKey(c => c.Id);
        builder.HasIndex(c => new { c.ResourceId, c.UserId }).IsUnique();
        builder.HasIndex(c => c.UserId);
    }
}

internal sealed class ResourceContributionConfiguration : IEntityTypeConfiguration<ResourceContribution>
{
    public void Configure(EntityTypeBuilder<ResourceContribution> builder)
    {
        builder.ToTable("resource_contributions", Schemas.Content);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Action).HasMaxLength(ResourceContribution.MaxActionLength);
        builder.HasIndex(c => new { c.ResourceId, c.At });
        builder.HasOne<Resource>().WithMany().HasForeignKey(c => c.ResourceId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ResourceVersionConfiguration : IEntityTypeConfiguration<ResourceVersion>
{
    public void Configure(EntityTypeBuilder<ResourceVersion> builder)
    {
        builder.ToTable("resource_versions", Schemas.Content);
        builder.HasIndex(v => v.PublishedAt);
        builder.HasKey(v => v.Id);
        builder.HasIndex(v => new { v.ResourceId, v.Number }).IsUnique();
        builder.Property(v => v.ChangeNote).HasMaxLength(ResourceVersion.MaxChangeNoteLength);
        builder.Property(v => v.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(v => v.Type).HasConversion<string>().HasMaxLength(30);
        builder.Property(v => v.Title).HasMaxLength(Resource.MaxTitleLength);
        builder.Property(v => v.Description).HasMaxLength(Resource.MaxDescriptionLength);
        builder.HasIndex(v => new { v.Status, v.ScheduledFor });

        // Library search (P5.5): a stored, weighted text vector (title A, description B and C; English stems and
        // plain words), trigram matching on titles for spelling mistakes, and array indexes for the filters.
        builder.Property<NpgsqlTypes.NpgsqlTsVector>("SearchVector")
            .HasColumnName("search_vector")
            .HasComputedColumnSql(
                "setweight(to_tsvector('english'::regconfig, coalesce(title, '')), 'A') || " +
                "setweight(to_tsvector('simple'::regconfig, coalesce(title, '')), 'A') || " +
                "setweight(to_tsvector('english'::regconfig, coalesce(description, '')), 'B') || " +
                "setweight(to_tsvector('simple'::regconfig, coalesce(description, '')), 'C')",
                stored: true);
        builder.HasIndex("SearchVector").HasMethod("gin");
        builder.HasIndex(v => v.Title).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_resource_versions_title_trgm");
        builder.HasIndex(v => v.Grades).HasMethod("gin");
        builder.HasIndex(v => v.SubjectCodes).HasMethod("gin");
        builder.HasIndex(v => v.TopicIds).HasMethod("gin");
        builder.Ignore(v => v.Checks);
        builder.Ignore(v => v.File);
        builder.Ignore(v => v.PreviewClipSeconds);
        builder.Property(v => v.VideoId).HasMaxLength(100);
        builder.Property(v => v.PreviewVideoId).HasMaxLength(100);
        builder.Property(v => v.VideoState).HasConversion<string>().HasMaxLength(20);
        builder.Property(v => v.PreviewVideoState).HasConversion<string>().HasMaxLength(20);
        builder.Property(v => v.FileKey).HasMaxLength(300);
        builder.Property(v => v.FileName).HasMaxLength(ResourceFile.MaxNameLength);
        builder.Property(v => v.FileSha256).HasMaxLength(64);
        builder.PrimitiveCollection<List<string>>("_checks").HasColumnName("checks");
        builder.PrimitiveCollection(v => v.Grades).HasField("_grades").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("grades");
        builder.PrimitiveCollection(v => v.SubjectCodes).HasField("_subjectCodes").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("subject_codes");
        builder.PrimitiveCollection(v => v.TopicIds).HasField("_topicIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("topic_ids");
        builder.PrimitiveCollection(v => v.ObjectiveIds).HasField("_objectiveIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("objective_ids");
        builder.PrimitiveCollection(v => v.Tags).HasField("_tags").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("tags");
    }
}

internal sealed class ResourceFileAccessConfiguration : IEntityTypeConfiguration<ResourceFileAccess>
{
    public void Configure(EntityTypeBuilder<ResourceFileAccess> builder)
    {
        builder.ToTable("resource_file_accesses", Schemas.Content);
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Mode).HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.IpAddress).HasMaxLength(64);
        builder.HasIndex(a => new { a.ResourceId, a.At });
        builder.HasIndex(a => new { a.UserId, a.At });
        builder.HasIndex(a => a.At);
    }
}

internal sealed class ResourceCommentConfiguration : IEntityTypeConfiguration<ResourceComment>
{
    public void Configure(EntityTypeBuilder<ResourceComment> builder)
    {
        builder.ToTable("resource_comments", Schemas.Content);
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Kind).HasConversion<string>().HasMaxLength(30);
        builder.Property(c => c.Body).HasMaxLength(ResourceComment.MaxBodyLength);
        builder.HasIndex(c => new { c.ResourceId, c.CreatedAt });
    }
}

/// <summary>Once a minute, with the background jobs: publishes scheduled resources whose time has come, and brings videos still processing up to date.</summary>
internal sealed partial class ScheduledPublisher(IServiceScopeFactory scopes, ILogger<ScheduledPublisher> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: a normal end, not a failure.
        }
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<PublishDueResources, int>>();
                var result = await handler.Handle(new PublishDueResources(), stoppingToken);
                if (result is { IsSuccess: true, Value: > 0 })
                {
                    LogPublished(result.Value);
                }

                // A fresh scope: each piece of work commits on its own.
                await using var videoScope = scopes.CreateAsyncScope();
                await videoScope.ServiceProvider.GetRequiredService<ICommandHandler<RefreshVideosInProgress, int>>()
                    .Handle(new RefreshVideosInProgress(), stoppingToken);

                // Attempts whose time ran out are submitted, so their written answers reach the graders.
                await using var attemptScope = scopes.CreateAsyncScope();
                await attemptScope.ServiceProvider.GetRequiredService<ICommandHandler<Application.Assessments.SubmitExpiredAttempts, int>>()
                    .Handle(new Application.Assessments.SubmitExpiredAttempts(), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Published {Count} scheduled resources")]
    private partial void LogPublished(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing scheduled resources failed")]
    private partial void LogFailed(Exception exception);
}
