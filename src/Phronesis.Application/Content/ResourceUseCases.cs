using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.People;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

// ---------------------------------------------------------------- ports

public interface IResourceRepository
{
    void Add(Resource resource);

    /// <summary>Records someone opening a resource's file.</summary>
    void Add(ResourceFileAccess access);

    /// <summary>Records a change made by someone working on the resource.</summary>
    void Add(ResourceContribution contribution);

    Task<Resource?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Resources with a video still uploading or processing at the video service.</summary>
    Task<IReadOnlyList<Resource>> WithVideosInProgressAsync(CancellationToken cancellationToken);

    /// <summary>Scheduled resources whose publishing time has come.</summary>
    Task<IReadOnlyList<Resource>> DueForPublishingAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Which of the given sub-strands another free, unarchived resource already covers.</summary>
    Task<IReadOnlyList<Guid>> FreeSampleTopicsAsync(IReadOnlyCollection<Guid> topicIds, Guid exceptResourceId, CancellationToken cancellationToken);
}

/// <summary>Where a sub-strand sits in the curriculum, for checking a resource's classification.</summary>
public sealed record TopicPlace(Guid Id, int Grade, string SubjectCode, bool IsArchived);

/// <summary>Which sub-strand a learning outcome belongs to.</summary>
public sealed record ObjectivePlace(Guid Id, Guid SubStrandId, bool IsArchived);

/// <summary>Curriculum facts the content module needs, read from the curriculum's tables.</summary>
public interface IClassificationLookup
{
    Task<IReadOnlyList<TopicPlace>> TopicsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    Task<IReadOnlyList<ObjectivePlace>> ObjectivesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Sub-strands with their grade, subject, number and name, for messages.</summary>
    Task<IReadOnlyList<ClassifiedTopic>> TopicNamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

public interface IResourceReader
{
    Task<ResourceDetail?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The live version of a published, unarchived resource; null otherwise.</summary>
    Task<PublishedResource?> GetPublishedAsync(Guid id, CancellationToken cancellationToken);

    Task<PagedResult<ResourceSummary>> ListAsync(ResourceFilter filter, PageRequest page, CancellationToken cancellationToken);

    /// <summary>The resource's contribution history, newest first.</summary>
    Task<IReadOnlyList<ResourceContributionView>> ContributionsAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Versions waiting for a reviewer (oldest first) and versions in review; or only the given reviewer's.</summary>
    Task<PagedResult<ReviewQueueItem>> ReviewQueueAsync(Guid? reviewerUserId, PageRequest page, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

public sealed record ResourceAuthor(Guid Id, string Name);

public sealed record ResourceLicenceView(LicenceType Type, string RightsHolder, string? Reference, DateOnly? ExpiresOn);

public sealed record ResourceAccessSettings(AccessLevel Level, int? PreviewPages);

/// <summary>A version's video (or preview clip) at the video service.</summary>
public sealed record ResourceVideoView(VideoState State, int? Seconds);

public sealed record ClassifiedSubject(string Code, string Name);

public sealed record ClassifiedTopic(Guid Id, int Grade, string SubjectCode, string Number, string Name);

public sealed record ClassifiedObjective(Guid Id, Guid SubStrandId, string Text);

public sealed record ResourceClassification(
    IReadOnlyList<int> Grades, IReadOnlyList<ClassifiedSubject> Subjects, IReadOnlyList<ClassifiedTopic> Topics, IReadOnlyList<ClassifiedObjective> Objectives, IReadOnlyList<string> Tags);

public sealed record ResourcePerson(Guid Id, string Name);

/// <summary>A version's document: its name, size and page count. The file itself is opened through a signed link.</summary>
public sealed record ResourceFileView(string Name, long SizeBytes, int Pages, DateTimeOffset UploadedAt);

/// <summary>A version and its review: who reviewed it, what they confirmed, and when it was decided, scheduled or published.</summary>
public sealed record ResourceVersionView(
    int Number,
    VersionStatus Status,
    string? ChangeNote,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SubmittedAt,
    ResourcePerson? Reviewer,
    DateTimeOffset? ReviewStartedAt,
    IReadOnlyList<ContentCheck> Checks,
    DateTimeOffset? DecidedAt,
    DateTimeOffset? ScheduledFor,
    DateTimeOffset? PublishedAt,
    ResourceFileView? File,
    ResourceVideoView? Video,
    ResourceVideoView? PreviewVideo,
    int? AssessmentVersion = null);

public sealed record ResourceCommentView(Guid Id, int Version, ResourcePerson Author, CommentKind Kind, string Body, Guid? ReplyToId, DateTimeOffset CreatedAt);

/// <summary>A version waiting for review or being reviewed.</summary>
public sealed record ReviewQueueItem(
    Guid Id, string Reference, ResourceType Type, string Title, ResourceStatus Status, ResourceAuthor Author, int Version,
    IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes, DateTimeOffset SubmittedAt, ResourcePerson? Reviewer);

public sealed record ResourceDetail(
    Guid Id,
    string Reference,
    ResourceType Type,
    string Title,
    string? Description,
    ResourceStatus Status,
    ResourceAuthor Author,
    ResourceLicenceView Licence,
    ResourceAccessSettings Access,
    DateTimeOffset? FeaturedAt,
    ExamDetails? Exam,
    MarkingSchemeLink? MarkingScheme,
    RightsEvidenceView? RightsEvidence,
    ResourceClassification Classification,
    int? PublishedVersion,
    IReadOnlyList<ResourceVersionView> Versions,
    IReadOnlyList<ResourceCommentView> Comments,
    IReadOnlyList<ResourceCoAuthorView> CoAuthors,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? AssessmentId = null);

/// <summary>A teacher working on the resource alongside its lead author.</summary>
public sealed record ResourceCoAuthorView(Guid Id, string Name, DateTimeOffset AddedAt);

public sealed record ResourceSummary(
    Guid Id, string Reference, ResourceType Type, string Title, ResourceStatus Status, ResourceAuthor Author,
    IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes, DateTimeOffset UpdatedAt);

/// <param name="AuthorUserId">Only resources this teacher leads or co-authors (a teacher's own list).</param>
/// <param name="Search">Words in the title or the reference.</param>
public sealed record ResourceFilter(Guid? AuthorUserId, ResourceStatus? Status, ResourceType? Type, int? Grade, string? SubjectCode, string? Search);

public static class ContentErrors
{
    public static readonly Error NotFound = Error.NotFound("content.not_found", "There is no such resource, or it isn't yours.");

    public static readonly Error NotContributor = Error.Conflict(
        "content.not_contributor",
        "You can contribute resources once your onboarding is complete: the teacher agreement accepted and the onboarding fee paid. Suspended and revoked teachers can't contribute.");

    public static ValidationError Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = [message] });
}

// ---------------------------------------------------------------- who may do what

/// <summary>
/// Content staff (<c>content.manage</c>) see and change every resource. A teacher (<c>content.contribute</c>) sees and
/// changes only their own, and only while active: onboarding complete, with the teacher agreement (which carries the
/// content licence, D-026) accepted and the onboarding fee paid, and not suspended or revoked (D-030).
/// </summary>
internal sealed class ContentAccess(ICurrentUser user, ITeacherRepository teachers, Safeguarding.SafeguardingGate gate)
{
    public bool IsStaff => user.HasPermission(Permissions.Content.Manage);

    public bool IsReviewer => user.HasPermission(Permissions.Content.Review);

    public Guid UserId => user.RequiredUserId;

    public async Task<Result> CanContributeAsync(CancellationToken ct)
    {
        if (IsStaff)
        {
            return Result.Success();
        }

        var profile = user.HasPermission(Permissions.Content.Contribute) ? await teachers.FindProfileByUserAsync(user.RequiredUserId, ct) : null;
        if (profile is not { CanTeach: true })
        {
            return Result.Failure(ContentErrors.NotContributor);
        }

        return await gate.RefusalAsync(user.RequiredUserId, Domain.Safeguarding.RestrictionKind.Publishing, ct) is { } refused ? Result.Failure(refused) : Result.Success();
    }

    /// <summary>The resource if the caller may change it; not found otherwise, so others' resources aren't revealed.</summary>
    public async Task<Result<Resource>> EditableAsync(IResourceRepository repository, Guid id, CancellationToken ct)
    {
        var resource = await repository.FindAsync(id, ct);
        if (resource is null || (!IsStaff && !resource.IsWorkedOnBy(user.RequiredUserId)))
        {
            return ContentErrors.NotFound;
        }

        if (!IsStaff)
        {
            var allowed = await CanContributeAsync(ct);
            if (allowed.IsFailure)
            {
                return allowed.Error;
            }
        }

        return resource;
    }

    public bool CanSee(ResourceDetail detail) =>
        IsStaff || detail.Author.Id == user.RequiredUserId || detail.CoAuthors.Any(c => c.Id == user.RequiredUserId);

    /// <summary>Steps only the lead author (or content staff) takes: sending for review, new versions, withdrawing, inviting co-authors.</summary>
    public bool Leads(Resource resource) => IsStaff || resource.AuthorUserId == user.RequiredUserId;

    /// <summary>Reviewers see resources that have been sent for review at least once; never someone's unsent draft.</summary>
    public bool CanReview(ResourceDetail detail) => IsReviewer && detail.Versions.Any(v => v.SubmittedAt is not null);
}

// ---------------------------------------------------------------- queries

public sealed record GetResource(Guid Id) : IQuery<ResourceDetail>;

internal sealed class GetResourceHandler(IResourceReader reader, ContentAccess access) : IQueryHandler<GetResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(GetResource query, CancellationToken cancellationToken) =>
        await reader.GetAsync(query.Id, cancellationToken) is { } detail && access.CanSee(detail) ? detail : ContentErrors.NotFound;
}

/// <summary>Resources for content staff, newest change first.</summary>
public sealed record ListResources(ResourceStatus? Status, ResourceType? Type, int? Grade, string? SubjectCode, string? Search, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<ResourceSummary>>;

internal sealed class ListResourcesHandler(IResourceReader reader) : IQueryHandler<ListResources, PagedResult<ResourceSummary>>
{
    public async Task<Result<PagedResult<ResourceSummary>>> Handle(ListResources q, CancellationToken cancellationToken) =>
        await reader.ListAsync(new ResourceFilter(null, q.Status, q.Type, q.Grade, q.SubjectCode, q.Search), new PageRequest(q.Page, q.Size), cancellationToken);
}

/// <summary>The caller's own resources, newest change first.</summary>
public sealed record ListMyResources(ResourceStatus? Status, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<ResourceSummary>>;

internal sealed class ListMyResourcesHandler(IResourceReader reader, ICurrentUser user) : IQueryHandler<ListMyResources, PagedResult<ResourceSummary>>
{
    public async Task<Result<PagedResult<ResourceSummary>>> Handle(ListMyResources q, CancellationToken cancellationToken) =>
        await reader.ListAsync(new ResourceFilter(user.RequiredUserId, q.Status, null, null, null, null), new PageRequest(q.Page, q.Size), cancellationToken);
}
