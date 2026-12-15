using Phronesis.Domain.Common;

namespace Phronesis.Domain.Content;

/// <summary>
/// A teacher working on a resource alongside its lead author. Co-authors edit the working copy and join the review
/// conversation; only the lead author sends it for review, starts a new version or withdraws it.
/// </summary>
public sealed class ResourceCoAuthor : Entity
{
    private ResourceCoAuthor()
    {
    }

    public Guid ResourceId { get; private set; }

    public Guid UserId { get; private set; }

    public Guid AddedBy { get; private set; }

    public DateTimeOffset AddedAt { get; private set; }

    internal static ResourceCoAuthor Create(Guid resourceId, Guid userId, Guid by, DateTimeOffset at) =>
        new() { ResourceId = resourceId, UserId = userId, AddedBy = by, AddedAt = at };
}

/// <summary>
/// One change someone working on a resource made: what they did and to which version. Kept for attribution after
/// co-authors leave, so the history of who wrote what survives.
/// </summary>
public sealed class ResourceContribution : Entity
{
    public const int MaxActionLength = 60;

    private ResourceContribution()
    {
    }

    public Guid ResourceId { get; private set; }

    public Guid UserId { get; private set; }

    /// <summary>The audited action, e.g. <c>content.resource_update</c>.</summary>
    public string Action { get; private set; } = string.Empty;

    public int Version { get; private set; }

    public DateTimeOffset At { get; private set; }

    public static ResourceContribution Record(Guid resourceId, Guid userId, string action, int version, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        return new() { ResourceId = resourceId, UserId = userId, Action = action[..Math.Min(action.Length, MaxActionLength)], Version = version, At = at };
    }
}

/// <summary>A teacher was invited to work on a resource. They are told.</summary>
public sealed record ResourceCoAuthorAdded(Guid ResourceId, Guid UserId, Guid AddedBy, DateTimeOffset At) : DomainEvent(At);

public sealed partial class Resource
{
    /// <summary>Co-authors besides the lead author.</summary>
    public const int MaxCoAuthors = 5;

    private readonly List<ResourceCoAuthor> _coAuthors = [];

    public IReadOnlyList<ResourceCoAuthor> CoAuthors => _coAuthors.AsReadOnly();

    public bool IsCoAuthor(Guid userId) => _coAuthors.Any(c => c.UserId == userId);

    /// <summary>The lead author or a co-author: someone who works on the resource.</summary>
    public bool IsWorkedOnBy(Guid userId) => userId == AuthorUserId || IsCoAuthor(userId);

    /// <summary>Adds a teacher as co-author. The caller checks that they are an active teacher and who may invite.</summary>
    public Result AddCoAuthor(Guid userId, Guid by, DateTimeOffset at)
    {
        if (Status == ResourceStatus.Archived)
        {
            return Result.Failure(ResourceErrors.WrongState("is archived"));
        }

        if (userId == AuthorUserId)
        {
            return Result.Failure(Error.Conflict("content.already_author", "That teacher is the resource's lead author."));
        }

        if (IsCoAuthor(userId))
        {
            return Result.Failure(Error.Conflict("content.already_co_author", "That teacher is already a co-author."));
        }

        if (Status == ResourceStatus.InReview && Working.ReviewerUserId == userId)
        {
            return Result.Failure(Error.Conflict("content.reviewing", "That teacher is reviewing this version, so they can't be its co-author."));
        }

        if (_coAuthors.Count >= MaxCoAuthors)
        {
            return Result.Failure(Error.Conflict("content.co_author_limit", $"A resource can have at most {MaxCoAuthors} co-authors."));
        }

        _coAuthors.Add(ResourceCoAuthor.Create(Id, userId, by, at));
        Raise(new ResourceCoAuthorAdded(Id, userId, by, at));
        return Result.Success();
    }

    /// <summary>Removes a co-author, or lets one leave. Their contributions stay in the history.</summary>
    public Result RemoveCoAuthor(Guid userId)
    {
        var coAuthor = _coAuthors.FirstOrDefault(c => c.UserId == userId);
        if (coAuthor is null)
        {
            return Result.Failure(Error.NotFound("content.not_co_author", "That teacher isn't a co-author of this resource."));
        }

        _coAuthors.Remove(coAuthor);
        return Result.Success();
    }
}
