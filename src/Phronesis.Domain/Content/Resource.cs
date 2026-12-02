using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Content;

/// <summary>What kind of learning material a resource is. Past papers, notes, videos and the rest are all resources (database spec, M11).</summary>
public enum ResourceType
{
    Notes,
    PastPaper,
    TopicalQuestions,
    Exercise,
    Exam,
    MarkingScheme,
    Video,
    Animation,
    ClassMaterial,
    TeacherResource,
}

/// <summary>Where a resource is in its life. Review and publishing states arrive with the lifecycle (P5.2).</summary>
public enum ResourceStatus
{
    /// <summary>Being written; only its author and content staff see it.</summary>
    Draft,

    /// <summary>Withdrawn. Kept, never deleted, so references and history stay meaningful.</summary>
    Archived,
}

/// <summary>On what terms Phronesis uses a resource (D-026).</summary>
public enum LicenceType
{
    /// <summary>Made by Phronesis; Phronesis holds the rights.</summary>
    PhronesisOriginal,

    /// <summary>A teacher's own work: the teacher keeps ownership and licenses it to Phronesis under the teacher agreement.</summary>
    ContributorLicence,

    /// <summary>Someone else's work used with their written permission; the reference identifies that permission.</summary>
    ThirdPartyLicence,

    /// <summary>Published under an open licence (e.g. CC BY 4.0); the reference names the licence.</summary>
    OpenLicence,
}

/// <summary>Who holds the rights to a resource and on what terms Phronesis uses it.</summary>
public sealed record ResourceLicence(LicenceType Type, string RightsHolder, string? Reference, DateOnly? ExpiresOn)
{
    public const int MaxRightsHolderLength = 200;
    public const int MaxReferenceLength = 300;

    public static Result<ResourceLicence> Create(LicenceType type, string? rightsHolder, string? reference, DateOnly? expiresOn)
    {
        var errors = new Dictionary<string, string[]>();
        var holder = rightsHolder?.Trim() ?? string.Empty;
        var refText = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
        if (!Enum.IsDefined(type))
        {
            errors["type"] = ["Choose how Phronesis may use this resource."];
        }

        if (holder.Length is 0 or > MaxRightsHolderLength)
        {
            errors["rightsHolder"] = [$"Enter who holds the rights, in up to {MaxRightsHolderLength} characters."];
        }

        if (refText is { Length: > MaxReferenceLength })
        {
            errors["reference"] = [$"Keep the reference to {MaxReferenceLength} characters."];
        }
        else if (refText is null && type is LicenceType.ThirdPartyLicence)
        {
            errors["reference"] = ["Identify the written permission, e.g. the letter's date and who signed it."];
        }
        else if (refText is null && type is LicenceType.OpenLicence)
        {
            errors["reference"] = ["Name the licence, e.g. CC BY 4.0."];
        }

        return errors.Count > 0
            ? Result.Failure<ResourceLicence>(new ValidationError(errors))
            : new ResourceLicence(type, holder, refText, expiresOn);
    }
}

/// <summary>
/// One version of a resource. Version 1 is created with the resource; later versions go through review while
/// the published one stays live (P5.2). Files and text arrive with media (P5.4).
/// </summary>
public sealed class ResourceVersion : Entity
{
    public const int MaxChangeNoteLength = 500;

    private ResourceVersion()
    {
    }

    public Guid ResourceId { get; private set; }

    public int Number { get; private set; }

    /// <summary>What changed in this version, in the author's words.</summary>
    public string? ChangeNote { get; private set; }

    public Guid CreatedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static ResourceVersion Start(Guid resourceId, int number, string? changeNote, Guid by, DateTimeOffset at) =>
        new() { ResourceId = resourceId, Number = number, ChangeNote = changeNote, CreatedBy = by, CreatedAt = at };
}

/// <summary>
/// A learning resource: what it is, who made it, where it sits in the curriculum and on what terms Phronesis
/// uses it. Classification may reach across grades and subjects (a revision pack for Grades 7–9, say).
/// Curriculum references are stored as grade numbers, subject codes and sub-strand and learning-outcome IDs;
/// the application checks them against the curriculum, since modules don't reference each other's types.
/// </summary>
public sealed partial class Resource : AggregateRoot
{
    public const int MaxTitleLength = 200;
    public const int MaxDescriptionLength = 2000;
    public const int MaxGrades = 6;
    public const int MaxSubjects = 10;
    public const int MaxTopics = 50;
    public const int MaxObjectives = 100;
    public const int MaxTags = 20;
    public const int MaxTagLength = 40;

    private readonly List<int> _grades = [];
    private readonly List<string> _subjectCodes = [];
    private readonly List<Guid> _topicIds = [];
    private readonly List<Guid> _objectiveIds = [];
    private readonly List<string> _tags = [];
    private readonly List<ResourceVersion> _versions = [];

    private Resource()
    {
    }

    /// <summary>A sequential number given by the database when the resource is first saved; shown as <see cref="Reference"/>.</summary>
    public int Number { get; private set; }

    /// <summary>The reference people quote, e.g. <c>R000042</c>. Empty until the resource is saved.</summary>
    public string Reference => Number > 0 ? $"R{Number:D6}" : string.Empty;

    public ResourceType Type { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string? Description { get; private set; }

    public Guid AuthorUserId { get; private set; }

    public ResourceStatus Status { get; private set; }

    public LicenceType LicenceType { get; private set; }

    public string RightsHolder { get; private set; } = string.Empty;

    public string? LicenceReference { get; private set; }

    public DateOnly? LicenceExpiresOn { get; private set; }

    public ResourceLicence Licence => new(LicenceType, RightsHolder, LicenceReference, LicenceExpiresOn);

    public IReadOnlyList<int> Grades => _grades.AsReadOnly();

    public IReadOnlyList<string> SubjectCodes => _subjectCodes.AsReadOnly();

    /// <summary>Sub-strands (topics) the resource covers.</summary>
    public IReadOnlyList<Guid> TopicIds => _topicIds.AsReadOnly();

    /// <summary>Learning outcomes the resource addresses.</summary>
    public IReadOnlyList<Guid> ObjectiveIds => _objectiveIds.AsReadOnly();

    public IReadOnlyList<string> Tags => _tags.AsReadOnly();

    public IReadOnlyList<ResourceVersion> Versions => _versions.AsReadOnly();

    public bool IsEditable => Status == ResourceStatus.Draft;

    public static Result<Resource> Draft(Guid authorUserId, ResourceType type, string? title, string? description, ResourceLicence licence, DateTimeOffset at)
    {
        if (authorUserId == Guid.Empty)
        {
            throw new ArgumentException("A resource has an author.", nameof(authorUserId));
        }

        ArgumentNullException.ThrowIfNull(licence);
        var resource = new Resource { AuthorUserId = authorUserId, Status = ResourceStatus.Draft };
        var described = resource.Describe(type, title, description);
        if (described.IsFailure)
        {
            return described.Error;
        }

        resource.ApplyLicence(licence);
        resource._versions.Add(ResourceVersion.Start(resource.Id, 1, null, authorUserId, at));
        return resource;
    }

    public Result Describe(ResourceType type, string? title, string? description)
    {
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        var errors = new Dictionary<string, string[]>();
        var t = title?.Trim() ?? string.Empty;
        var d = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (!Enum.IsDefined(type))
        {
            errors["type"] = ["Choose what kind of resource this is."];
        }

        if (t.Length is 0 or > MaxTitleLength)
        {
            errors["title"] = [$"Enter a title of up to {MaxTitleLength} characters."];
        }

        if (d is { Length: > MaxDescriptionLength })
        {
            errors["description"] = [$"Keep the description to {MaxDescriptionLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        Type = type;
        Title = t;
        Description = d;
        return Result.Success();
    }

    /// <summary>
    /// Replaces the classification and tags. Checks sizes and formats only; whether the grades, subjects,
    /// topics and outcomes exist and fit together is checked against the curriculum by the caller.
    /// </summary>
    public Result Classify(IEnumerable<int> grades, IEnumerable<string> subjectCodes, IEnumerable<Guid> topicIds, IEnumerable<Guid> objectiveIds, IEnumerable<string> tags)
    {
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        var g = grades.Distinct().Order().ToList();
        var s = subjectCodes.Select(c => c?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        var t = topicIds.Distinct().ToList();
        var o = objectiveIds.Distinct().ToList();
        var tagList = tags.Select(NormalizeTag).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();

        var errors = new Dictionary<string, string[]>();
        if (g.Count > MaxGrades)
        {
            errors["grades"] = [$"Choose up to {MaxGrades} grades."];
        }

        if (s.Count > MaxSubjects)
        {
            errors["subjects"] = [$"Choose up to {MaxSubjects} subjects."];
        }

        if (t.Count > MaxTopics || t.Contains(Guid.Empty))
        {
            errors["topics"] = [$"Choose up to {MaxTopics} sub-strands."];
        }

        if (o.Count > MaxObjectives || o.Contains(Guid.Empty))
        {
            errors["objectives"] = [$"Choose up to {MaxObjectives} learning outcomes."];
        }

        if (tagList.Count > MaxTags || tagList.Any(x => x.Length > MaxTagLength || !TagFormat().IsMatch(x)))
        {
            errors["tags"] = [$"Use up to {MaxTags} tags of up to {MaxTagLength} letters, digits, spaces or hyphens."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        Replace(_grades, g);
        Replace(_subjectCodes, s);
        Replace(_topicIds, t);
        Replace(_objectiveIds, o);
        Replace(_tags, tagList);
        return Result.Success();
    }

    public Result SetLicence(ResourceLicence licence)
    {
        ArgumentNullException.ThrowIfNull(licence);
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        ApplyLicence(licence);
        return Result.Success();
    }

    /// <summary>Withdraws a draft. Published resources are withdrawn through the lifecycle (P5.2).</summary>
    public Result Archive()
    {
        if (Status != ResourceStatus.Draft)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        Status = ResourceStatus.Archived;
        return Result.Success();
    }

    /// <summary>Tags are compared in lower case with single spaces, so "Past Papers" and "past  papers" are one tag.</summary>
    public static string NormalizeTag(string? tag) => string.Join(' ', (tag ?? string.Empty).Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private void ApplyLicence(ResourceLicence licence)
    {
        LicenceType = licence.Type;
        RightsHolder = licence.RightsHolder;
        LicenceReference = licence.Reference;
        LicenceExpiresOn = licence.ExpiresOn;
    }

    private static void Replace<T>(List<T> list, IEnumerable<T> items)
    {
        list.Clear();
        list.AddRange(items);
    }

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} \-]*$")]
    private static partial Regex TagFormat();
}

public static class ResourceErrors
{
    public static readonly Error NotEditable = Error.Conflict("content.not_editable", "Only a draft can be changed.");
}
