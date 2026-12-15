using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Application.People;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

// ---------------------------------------------------------------- co-authors (P9.4)

/// <summary>A change someone working on the resource made, for its contribution history.</summary>
public sealed record ResourceContributionView(ResourcePerson Person, string Action, int Version, DateTimeOffset At);

public static class CollaborationErrors
{
    /// <summary>One message whether or not the address belongs to someone, so the form can't be used to find accounts.</summary>
    public static readonly Error NotATeacher = Error.Conflict(
        "content.not_a_teacher", "Co-authors must be active Phronesis teachers. Check the email address the teacher signs in with.");
}

/// <summary>
/// The lead author (or content staff) invites an active teacher, by the email they sign in with, to work on the
/// resource. Co-authors edit the working copy and comment; only the lead author sends it for review.
/// </summary>
[Audited("content.co_author_add")]
public sealed record AddResourceCoAuthor(Guid Id, string Email) : ICommand<ResourceDetail>;

internal sealed class AddResourceCoAuthorHandler(ResourceEditing editing, IIdentityRepository identity, ITeacherRepository teachers, IClock clock)
    : ICommandHandler<AddResourceCoAuthor, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(AddResourceCoAuthor command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var resource = found.Value;
        if (!editing.Access.Leads(resource))
        {
            return ResourceErrors.NotLead;
        }

        var address = Domain.Identity.EmailAddress.Create(command.Email);
        if (address.IsFailure)
        {
            return ContentErrors.Invalid("email", "Enter the teacher's email address.");
        }

        var user = await identity.FindUserByEmailAsync(address.Value.Normalized, ct);
        var profile = user is { CanSignIn: true } ? await teachers.FindProfileByUserAsync(user.Id, ct) : null;
        if (user is null || profile is not { CanTeach: true })
        {
            return CollaborationErrors.NotATeacher;
        }

        var added = resource.AddCoAuthor(user.Id, editing.Access.UserId, clock.UtcNow);
        return added.IsFailure
            ? added.Error
            : await editing.SavedAsync("content.co_author_add", resource, null, new { CoAuthor = user.Id }, ct);
    }
}

/// <summary>The lead author (or content staff) removes a co-author, or a co-author leaves. What they wrote stays attributed to them.</summary>
[Audited("content.co_author_remove")]
public sealed record RemoveResourceCoAuthor(Guid Id, Guid UserId) : ICommand<Unit>;

internal sealed class RemoveResourceCoAuthorHandler(IResourceRepository repository, ContentAccess access, IAuditTrail audit)
    : ICommandHandler<RemoveResourceCoAuthor, Unit>
{
    public async Task<Result<Unit>> Handle(RemoveResourceCoAuthor command, CancellationToken ct)
    {
        var resource = await repository.FindAsync(command.Id, ct);
        if (resource is null || !(access.IsStaff || resource.IsWorkedOnBy(access.UserId)))
        {
            return ContentErrors.NotFound;
        }

        if (!access.Leads(resource) && command.UserId != access.UserId)
        {
            return ResourceErrors.NotLead;
        }

        var removed = resource.RemoveCoAuthor(command.UserId);
        if (removed.IsFailure)
        {
            return removed.Error;
        }

        audit.Record("content.co_author_remove", "Resource", resource.Id.ToString(), new { CoAuthor = command.UserId }, null);
        return Unit.Value;
    }
}

/// <summary>Who on the resource's team changed what, newest first. For its team, content staff and its reviewers.</summary>
public sealed record ListResourceContributions(Guid Id) : IQuery<IReadOnlyList<ResourceContributionView>>;

internal sealed class ListResourceContributionsHandler(IResourceReader reader, ContentAccess access)
    : IQueryHandler<ListResourceContributions, IReadOnlyList<ResourceContributionView>>
{
    public async Task<Result<IReadOnlyList<ResourceContributionView>>> Handle(ListResourceContributions query, CancellationToken ct)
    {
        if (await reader.GetAsync(query.Id, ct) is not { } detail || !(access.CanSee(detail) || access.CanReview(detail)))
        {
            return ContentErrors.NotFound;
        }

        return Result.Success(await reader.ContributionsAsync(query.Id, ct));
    }
}
