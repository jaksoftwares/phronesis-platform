using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

/// <summary>What a person holds that unlocks premium content. Plans and subscriptions grant these (Phase 7).</summary>
public interface IEntitlements
{
    /// <summary>Whether the person holds the key now, covering these grades when the grant is limited to some grades.</summary>
    Task<bool> HoldsAsync(Guid userId, string key, IReadOnlyCollection<int>? grades, CancellationToken cancellationToken);
}

public static class EntitlementKeys
{
    /// <summary>Opens every premium learning resource.</summary>
    public const string Premium = Domain.Commerce.EntitlementCatalogue.ContentPremium;
}

/// <summary>How much of a resource the viewer may open.</summary>
public enum AccessMode
{
    Full,

    /// <summary>Only the preview: the opening pages or seconds.</summary>
    Preview,

    /// <summary>Nothing beyond its description.</summary>
    Locked,
}

/// <summary>Why the viewer gets that access; the library uses it to say what would unlock more.</summary>
public enum AccessReason
{
    Free,
    Entitled,
    Staff,
    Author,

    /// <summary>Premium and the viewer has no plan that includes it.</summary>
    NotEntitled,

    /// <summary>Premium and the viewer isn't signed in.</summary>
    SignInRequired,
}

/// <param name="PreviewPages">Pages a document preview shows.</param>
/// <param name="PreviewSeconds">Length of a video's preview clip.</param>
public sealed record AccessDecision(AccessLevel Level, AccessMode Mode, AccessReason Reason, int? PreviewPages, int? PreviewSeconds);

/// <summary>
/// Decides how much of a published resource the current viewer may open (D-026). Staff (content managers and
/// reviewers) and the author open everything; free resources open for everyone; premium ones open in full only
/// with the premium entitlement, and otherwise show their preview if they have one. Staff-only resources are
/// hidden from everyone else (null).
/// </summary>
public sealed class ResourceAccessPolicy(ICurrentUser user, IEntitlements entitlements)
{
    public bool IsStaff => user.HasPermission(Permissions.Content.Manage) || user.HasPermission(Permissions.Content.Review);

    public async Task<AccessDecision?> DecideAsync(
        AccessLevel level, Guid authorUserId, IReadOnlyCollection<int> grades, int? previewPages, int? previewSeconds, CancellationToken ct)
    {
        AccessDecision Open(AccessReason why) => new(level, AccessMode.Full, why, null, null);

        if (IsStaff)
        {
            return Open(AccessReason.Staff);
        }

        if (user.UserId is { } me && me == authorUserId)
        {
            return Open(AccessReason.Author);
        }

        switch (level)
        {
            case AccessLevel.StaffOnly:
                return null;
            case AccessLevel.Free:
                return Open(AccessReason.Free);
        }

        if (user.UserId is { } viewer && await entitlements.HoldsAsync(viewer, EntitlementKeys.Premium, grades, ct))
        {
            return Open(AccessReason.Entitled);
        }

        var hasPreview = previewPages is not null || previewSeconds is not null;
        return new AccessDecision(
            level,
            hasPreview ? AccessMode.Preview : AccessMode.Locked,
            user.UserId is null ? AccessReason.SignInRequired : AccessReason.NotEntitled,
            previewPages,
            previewSeconds);
    }
}

// ---------------------------------------------------------------- setting access (content staff)

/// <summary>
/// Sets who may open a resource and its preview (D-026). A free resource is its topics' one free sample: it must
/// cover at least one sub-strand, and no other free resource may cover the same one.
/// </summary>
[Audited("content.access_set")]
public sealed record SetResourceAccess(Guid Id, AccessLevel Access, int? PreviewPages) : ICommand<ResourceDetail>;

internal sealed class SetResourceAccessHandler(ResourceEditing editing, FreeSamples samples) : ICommandHandler<SetResourceAccess, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(SetResourceAccess command, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        if (resource is null || !editing.Access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        if (command.Access == AccessLevel.Free)
        {
            var sample = await samples.CheckAsync(resource.Id, resource.LiveTopicIds, ct);
            if (sample.IsFailure)
            {
                return sample.Error;
            }
        }

        var before = new { resource.Access, resource.PreviewPages };
        var set = resource.SetAccess(command.Access, command.PreviewPages);
        return set.IsFailure
            ? set.Error
            : await editing.SavedAsync("content.access_set", resource, before, new { resource.Access, resource.PreviewPages }, ct);
    }
}

/// <summary>The "one free sample per topic" rule (D-026).</summary>
internal sealed class FreeSamples(IResourceRepository repository, IClassificationLookup lookup)
{
    public async Task<Result> CheckAsync(Guid resourceId, IReadOnlyList<Guid> topics, CancellationToken ct)
    {
        if (topics.Count == 0)
        {
            return Result.Failure(ContentErrors.Invalid("access", "A free sample must cover at least one sub-strand. Classify it first."));
        }

        var taken = await repository.FreeSampleTopicsAsync(topics, resourceId, ct);
        if (taken.Count == 0)
        {
            return Result.Success();
        }

        var names = (await lookup.TopicNamesAsync(taken, ct)).Select(t => $"Grade {t.Grade} {t.SubjectCode} {t.Number} {t.Name}");
        return Result.Failure(Error.Conflict(
            "content.sample_taken", $"Each sub-strand has one free sample, and these already have one: {string.Join("; ", names)}."));
    }
}

// ---------------------------------------------------------------- the library view

/// <summary>A published resource as learners see it: the live version's copy and what the viewer may open.</summary>
public sealed record LibraryResource(
    Guid Id,
    string Reference,
    ResourceType Type,
    string Title,
    string? Description,
    ResourceAuthor Author,
    IReadOnlyList<ResourceAuthor> CoAuthors,
    ResourceClassification Classification,
    int Version,
    DateTimeOffset PublishedAt,
    ExamDetails? Exam,
    bool HasMarkingScheme,
    AccessDecision Access,
    LibraryAssessment? Assessment = null);

/// <summary>For an online assessment: what taking it involves, from the published version.</summary>
public sealed record LibraryAssessment(
    Domain.Assessments.AssessmentKind Kind, int Questions, int TotalMarks, int? TimeLimitMinutes, int? MaxAttempts,
    DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, Domain.Assessments.AnswerRelease AnswerRelease, string? Instructions);

/// <summary>The live version of a published resource, as stored.</summary>
public sealed record PublishedResource(
    Guid Id, string Reference, ResourceType Type, string Title, string? Description, ResourceAuthor Author, IReadOnlyList<ResourceAuthor> CoAuthors, ResourceClassification Classification,
    int Version, DateTimeOffset PublishedAt, AccessLevel Access, int? PreviewPages, int? PreviewSeconds, ExamDetails? Exam, bool HasMarkingScheme);
// PreviewSeconds: the live version's ready preview clip length, for premium videos.

public sealed record GetLibraryResource(Guid Id) : IQuery<LibraryResource>;

internal sealed class GetLibraryResourceHandler(IResourceReader reader, ResourceAccessPolicy policy, IResourceRepository resources, Assessments.IAssessmentRepository assessments)
    : IQueryHandler<GetLibraryResource, LibraryResource>
{
    public async Task<Result<LibraryResource>> Handle(GetLibraryResource query, CancellationToken cancellationToken)
    {
        var published = await reader.GetPublishedAsync(query.Id, cancellationToken);
        if (published is null)
        {
            return ContentErrors.NotFound;
        }

        var decision = await policy.DecideAsync(published.Access, published.Author.Id, published.Classification.Grades, published.PreviewPages, published.PreviewSeconds, cancellationToken);
        if (decision is null)
        {
            return ContentErrors.NotFound;
        }

        LibraryAssessment? assessment = null;
        var resource = await resources.FindAsync(published.Id, cancellationToken);
        var live = resource?.Versions.FirstOrDefault(v => v.Number == published.Version);
        var linked = resource?.AssessmentId is { } assessmentId ? await assessments.FindAsync(assessmentId, cancellationToken) : null;
        if (linked is not null && live?.AssessmentVersion is { } frozenNumber && linked.Versions.FirstOrDefault(v => v.Number == frozenNumber) is { } frozen)
        {
            var settings = frozen.Settings;
            assessment = new LibraryAssessment(linked.Kind, frozen.Items.Count, frozen.TotalMarks, settings.TimeLimitMinutes, settings.MaxAttempts,
                settings.OpensAt, settings.ClosesAt, settings.AnswerRelease, frozen.Instructions);
        }

        return new LibraryResource(
            published.Id, published.Reference, published.Type, published.Title, published.Description, published.Author, published.CoAuthors,
            published.Classification, published.Version, published.PublishedAt, published.Exam, published.HasMarkingScheme, decision, assessment);
    }
}
