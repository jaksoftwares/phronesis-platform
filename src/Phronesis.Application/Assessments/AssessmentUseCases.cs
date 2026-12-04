using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Application.Identity;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Assessments;

// ---------------------------------------------------------------- ports

public interface IAssessmentRepository
{
    void Add(Assessment assessment);

    Task<Assessment?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The bank questions with these IDs, with their versions.</summary>
    Task<IReadOnlyList<Question>> QuestionsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

public interface IAssessmentReader
{
    Task<AssessmentDetail?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A frozen version with every question in full, answer keys included: for reviewers and staff.</summary>
    Task<AssessmentVersionView?> GetVersionAsync(Guid id, int version, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

public sealed record AssessmentQuestionView(
    Guid QuestionId, string Reference, QuestionType Type, string Stem, int Marks, Difficulty Difficulty, QuestionStatus Status, int CurrentVersion);

public sealed record AssessmentVersionSummary(int Number, int Questions, int TotalMarks, DateTimeOffset CreatedAt);

public sealed record AssessmentDetail(
    Guid Id,
    string Reference,
    AssessmentKind Kind,
    Guid ResourceId,
    string ResourceReference,
    string Title,
    ResourceStatus ResourceStatus,
    ResourceAuthor Author,
    string? Instructions,
    AssessmentSettings Settings,
    IReadOnlyList<AssessmentQuestionView> Questions,
    int TotalMarks,
    IReadOnlyList<AssessmentVersionSummary> Versions);

/// <summary>A frozen question: the exact version learners take, with its answer key.</summary>
public sealed record FrozenQuestionView(Guid QuestionId, string Reference, int Marks, QuestionContentView Content);

public sealed record AssessmentVersionView(
    Guid AssessmentId, int Number, AssessmentKind Kind, string? Instructions, AssessmentSettings Settings, int TotalMarks, IReadOnlyList<FrozenQuestionView> Questions);

public static class AssessmentErrors
{
    public static readonly Error NotFound = Error.NotFound("assessment.not_found", "There is no such assessment, or it isn't yours.");

    public static Error QuestionUnavailable(string reference) =>
        Error.Conflict("assessment.question_unavailable", $"Question {reference} has been archived. Take it out of the assessment, or choose another.");
}

/// <summary>Which resource type an assessment is published as.</summary>
internal static class AssessmentResources
{
    public static ResourceType TypeFor(AssessmentKind kind) => kind == AssessmentKind.TopicalExercise ? ResourceType.TopicalQuestions : ResourceType.Exam;
}

// ---------------------------------------------------------------- shared steps

/// <summary>
/// An assessment is changed through its resource: whoever may change the resource (content staff, or its active
/// author) may change the assessment, and only while the resource is a draft or sent back for changes.
/// </summary>
internal sealed class AssessmentEditing(
    IAssessmentRepository repository, IAssessmentReader reader, IResourceRepository resources, ContentAccess access, IAuditTrail audit, IUnitOfWork unitOfWork)
{
    public IAssessmentRepository Repository => repository;

    public ContentAccess Access => access;

    public async Task<Result<Assessment>> EditableAsync(Guid id, CancellationToken ct)
    {
        var assessment = await repository.FindAsync(id, ct);
        if (assessment is null)
        {
            return AssessmentErrors.NotFound;
        }

        var resource = await access.EditableAsync(resources, assessment.ResourceId, ct);
        if (resource.IsFailure)
        {
            return resource.Error.Code == ContentErrors.NotFound.Code ? AssessmentErrors.NotFound : resource.Error;
        }

        return resource.Value.IsEditable ? assessment : ResourceErrors.NotEditable;
    }

    public async Task<Result<AssessmentDetail>> SavedAsync(string action, Assessment assessment, object? before, object? after, CancellationToken ct)
    {
        audit.Record(action, "Assessment", assessment.Id.ToString(), before, after);
        await unitOfWork.FlushAsync(ct);
        return await reader.GetAsync(assessment.Id, ct) is { } detail ? detail : AssessmentErrors.NotFound;
    }
}

/// <summary>Freezes an assessment when its resource is sent for review: locks each question's current version and records the set.</summary>
public sealed class AssessmentFreezer(IAssessmentRepository repository)
{
    public async Task<Result<int>> FreezeAsync(Guid assessmentId, DateTimeOffset at, CancellationToken ct)
    {
        var assessment = await repository.FindAsync(assessmentId, ct);
        if (assessment is null)
        {
            return Result.Failure<int>(AssessmentErrors.NotFound);
        }

        var questions = (await repository.QuestionsAsync(assessment.QuestionIds, ct)).ToDictionary(q => q.Id);
        var items = new List<AssessmentItem>();
        foreach (var id in assessment.QuestionIds)
        {
            if (!questions.TryGetValue(id, out var question) || question.Status != QuestionStatus.Active)
            {
                return Result.Failure<int>(AssessmentErrors.QuestionUnavailable(question?.Reference ?? id.ToString()));
            }

            items.Add(new AssessmentItem(id, question.LockCurrent(), question.Current.Marks));
        }

        return assessment.Freeze(items, at);
    }
}

// ---------------------------------------------------------------- commands

/// <summary>
/// Starts an assessment, and the learning resource it will be published as (a Topical Questions resource for an
/// exercise; an Exam resource for a timed test or mock exam). The resource carries its title, classification,
/// access, review and publishing.
/// </summary>
[Audited("assessment.create")]
public sealed record CreateAssessment(AssessmentKind Kind, string Title, string? Description) : ICommand<AssessmentDetail>;

internal sealed class CreateAssessmentHandler(AssessmentEditing editing, IResourceRepository resources, IIdentityRepository identity, IAuditTrail audit, IClock clock)
    : ICommandHandler<CreateAssessment, AssessmentDetail>
{
    public async Task<Result<AssessmentDetail>> Handle(CreateAssessment command, CancellationToken ct)
    {
        var access = editing.Access;
        var allowed = await access.CanContributeAsync(ct);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        if (!Enum.IsDefined(command.Kind))
        {
            return ContentErrors.Invalid("kind", "Choose a topical exercise, a timed test or a mock exam.");
        }

        var licence = await AuthorLicence.ForAsync(access, identity, ct);
        if (licence.IsFailure)
        {
            return licence.Error;
        }

        var resource = Resource.Draft(access.UserId, AssessmentResources.TypeFor(command.Kind), command.Title, command.Description, licence.Value, clock.UtcNow);
        if (resource.IsFailure)
        {
            return resource.Error;
        }

        var assessment = Assessment.Create(resource.Value.Id, access.UserId, command.Kind);
        resource.Value.LinkAssessment(assessment.Id);
        resources.Add(resource.Value);
        editing.Repository.Add(assessment);
        audit.Record("content.resource_create", "Resource", resource.Value.Id.ToString(), null, new { resource.Value.Type, resource.Value.Title, Assessment = assessment.Id });
        return await editing.SavedAsync("assessment.create", assessment, null, new { command.Kind, Resource = resource.Value.Id }, ct);
    }
}

[Audited("assessment.configure")]
public sealed record ConfigureAssessment(
    Guid Id, int? TimeLimitMinutes, int? MaxAttempts, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, AnswerRelease AnswerRelease,
    bool ShuffleQuestions, bool ShuffleOptions, string? Instructions) : ICommand<AssessmentDetail>;

internal sealed class ConfigureAssessmentHandler(AssessmentEditing editing) : ICommandHandler<ConfigureAssessment, AssessmentDetail>
{
    public async Task<Result<AssessmentDetail>> Handle(ConfigureAssessment command, CancellationToken ct)
    {
        var found = await editing.EditableAsync(command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var assessment = found.Value;
        var settings = AssessmentSettings.Create(
            assessment.Kind, command.TimeLimitMinutes, command.MaxAttempts, command.OpensAt, command.ClosesAt, command.AnswerRelease, command.ShuffleQuestions, command.ShuffleOptions);
        if (settings.IsFailure)
        {
            return settings.Error;
        }

        var before = assessment.Settings;
        var configured = assessment.Configure(settings.Value, command.Instructions);
        return configured.IsFailure ? configured.Error : await editing.SavedAsync("assessment.configure", assessment, before, assessment.Settings, ct);
    }
}

/// <summary>
/// Sets the assessment's questions, in order. Content staff may use any active question in the bank; a teacher
/// uses their own.
/// </summary>
[Audited("assessment.questions_set")]
public sealed record SetAssessmentQuestions(Guid Id, IReadOnlyList<Guid> Questions) : ICommand<AssessmentDetail>;

internal sealed class SetAssessmentQuestionsHandler(AssessmentEditing editing) : ICommandHandler<SetAssessmentQuestions, AssessmentDetail>
{
    public async Task<Result<AssessmentDetail>> Handle(SetAssessmentQuestions command, CancellationToken ct)
    {
        var found = await editing.EditableAsync(command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var ids = command.Questions ?? [];
        var questions = (await editing.Repository.QuestionsAsync(ids.Distinct().ToList(), ct)).ToDictionary(q => q.Id);
        foreach (var id in ids)
        {
            if (!questions.TryGetValue(id, out var question) || (!editing.Access.IsStaff && question.AuthorUserId != editing.Access.UserId))
            {
                return ContentErrors.Invalid("questions", "Choose questions from the bank that you may use.");
            }

            if (question.Status != QuestionStatus.Active)
            {
                return AssessmentErrors.QuestionUnavailable(question.Reference);
            }
        }

        var assessment = found.Value;
        var before = assessment.QuestionIds.ToList();
        var set = assessment.SetQuestions(ids);
        return set.IsFailure ? set.Error : await editing.SavedAsync("assessment.questions_set", assessment, before, assessment.QuestionIds, ct);
    }
}

// ---------------------------------------------------------------- queries

public sealed record GetAssessment(Guid Id) : IQuery<AssessmentDetail>;

internal sealed class GetAssessmentHandler(IAssessmentReader reader, ContentAccess access) : IQueryHandler<GetAssessment, AssessmentDetail>
{
    public async Task<Result<AssessmentDetail>> Handle(GetAssessment query, CancellationToken cancellationToken) =>
        await reader.GetAsync(query.Id, cancellationToken) is { } detail && (access.IsStaff || detail.Author.Id == access.UserId)
            ? detail
            : AssessmentErrors.NotFound;
}

/// <summary>
/// The assessment a resource version was sent for review with, every question in full with its answer key: for
/// the reviewer, content staff and the author. <paramref name="Version"/> is the resource's version (default: the newest).
/// </summary>
public sealed record GetResourceAssessment(Guid ResourceId, int? Version) : IQuery<AssessmentVersionView>;

internal sealed class GetResourceAssessmentHandler(IResourceRepository resources, IAssessmentReader reader, ContentAccess access)
    : IQueryHandler<GetResourceAssessment, AssessmentVersionView>
{
    public async Task<Result<AssessmentVersionView>> Handle(GetResourceAssessment query, CancellationToken cancellationToken)
    {
        var resource = await resources.FindAsync(query.ResourceId, cancellationToken);
        var reviewer = access.IsReviewer && resource?.Versions.Any(v => v.SubmittedAt is not null) == true;
        if (resource?.AssessmentId is not { } assessmentId || !(access.IsStaff || reviewer || resource.AuthorUserId == access.UserId))
        {
            return AssessmentErrors.NotFound;
        }

        var version = query.Version is { } n ? resource.Versions.FirstOrDefault(v => v.Number == n) : resource.Working;
        return version?.AssessmentVersion is { } frozen && await reader.GetVersionAsync(assessmentId, frozen, cancellationToken) is { } view
            ? view
            : AssessmentErrors.NotFound;
    }
}
