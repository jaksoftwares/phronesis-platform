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

    Task<Resource?> FindAsync(Guid id, CancellationToken cancellationToken);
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
}

public interface IResourceReader
{
    Task<ResourceDetail?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PagedResult<ResourceSummary>> ListAsync(ResourceFilter filter, PageRequest page, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

public sealed record ResourceAuthor(Guid Id, string Name);

public sealed record ResourceLicenceView(LicenceType Type, string RightsHolder, string? Reference, DateOnly? ExpiresOn);

public sealed record ClassifiedSubject(string Code, string Name);

public sealed record ClassifiedTopic(Guid Id, int Grade, string SubjectCode, string Number, string Name);

public sealed record ClassifiedObjective(Guid Id, Guid SubStrandId, string Text);

public sealed record ResourceClassification(
    IReadOnlyList<int> Grades, IReadOnlyList<ClassifiedSubject> Subjects, IReadOnlyList<ClassifiedTopic> Topics, IReadOnlyList<ClassifiedObjective> Objectives, IReadOnlyList<string> Tags);

public sealed record ResourceVersionView(int Number, string? ChangeNote, DateTimeOffset CreatedAt);

public sealed record ResourceDetail(
    Guid Id,
    string Reference,
    ResourceType Type,
    string Title,
    string? Description,
    ResourceStatus Status,
    ResourceAuthor Author,
    ResourceLicenceView Licence,
    ResourceClassification Classification,
    IReadOnlyList<ResourceVersionView> Versions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ResourceSummary(
    Guid Id, string Reference, ResourceType Type, string Title, ResourceStatus Status, ResourceAuthor Author,
    IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes, DateTimeOffset UpdatedAt);

/// <param name="AuthorUserId">Only this author's resources (a teacher's own list).</param>
/// <param name="Search">Words in the title or the reference.</param>
public sealed record ResourceFilter(Guid? AuthorUserId, ResourceStatus? Status, ResourceType? Type, int? Grade, string? SubjectCode, string? Search);

public static class ContentErrors
{
    public static readonly Error NotFound = Error.NotFound("content.not_found", "There is no such resource, or it isn't yours.");

    public static readonly Error NotContributor = Error.Conflict(
        "content.not_contributor", "Accept the teacher agreement before you contribute resources. Suspended and revoked teachers can't contribute.");

    public static ValidationError Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = [message] });
}

// ---------------------------------------------------------------- who may do what

/// <summary>
/// Content staff (<c>content.manage</c>) see and change every resource. A teacher (<c>content.contribute</c>) sees and
/// changes only their own, and only after accepting the teacher agreement (it carries the content licence, D-026)
/// and while not suspended or revoked.
/// </summary>
internal sealed class ContentAccess(ICurrentUser user, ITeacherRepository teachers)
{
    public bool IsStaff => user.HasPermission(Permissions.Content.Manage);

    public Guid UserId => user.RequiredUserId;

    public async Task<Result> CanContributeAsync(CancellationToken ct)
    {
        if (IsStaff)
        {
            return Result.Success();
        }

        var profile = user.HasPermission(Permissions.Content.Contribute) ? await teachers.FindProfileByUserAsync(user.RequiredUserId, ct) : null;
        return profile is { AgreementAcceptedAt: not null, IsBlocked: false } ? Result.Success() : Result.Failure(ContentErrors.NotContributor);
    }

    /// <summary>The resource if the caller may change it; not found otherwise, so others' resources aren't revealed.</summary>
    public async Task<Result<Resource>> EditableAsync(IResourceRepository repository, Guid id, CancellationToken ct)
    {
        var resource = await repository.FindAsync(id, ct);
        if (resource is null || (!IsStaff && resource.AuthorUserId != user.RequiredUserId))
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

    public bool CanSee(ResourceDetail detail) => IsStaff || detail.Author.Id == user.RequiredUserId;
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
