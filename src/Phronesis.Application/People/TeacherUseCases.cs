using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Application.People;

public interface ITeacherRepository
{
    Task<TeacherProfile?> FindProfileByUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The person's most recent application, whatever its status.</summary>
    Task<TeacherApplication?> FindLatestApplicationAsync(Guid teacherUserId, CancellationToken cancellationToken);

    void Add(TeacherProfile profile);

    void Add(TeacherApplication application);
}

public static class TeacherErrors
{
    public static readonly Error NotATeacher =
        Error.Forbidden("people.not_a_teacher", "Only teacher accounts can apply to teach.");

    public static readonly Error DetailsFirst = Error.Conflict(
        "people.teacher_details_first", "Fill in your details first, then choose what you can teach.");
}

// ---------------------------------------------------------------- responses

public sealed record TeacherDetailsResponse(
    DateOnly DateOfBirth,
    int CountyCode,
    string PhoneNumber,
    string Bio,
    int YearsOfExperience,
    string? TscNumber,
    IReadOnlyList<TeacherQualification> Qualifications);

/// <param name="ByYou">You made this move (started or submitted); otherwise a reviewer did.</param>
/// <param name="Note">The reviewer's reason, for changes requested and decisions.</param>
public sealed record ApplicationHistoryItem(ApplicationStatus Status, DateTimeOffset At, bool ByYou, string? Note);

/// <summary>Your application to teach, as far as it has got.</summary>
/// <param name="Started">False until the first save; the rest is then empty.</param>
/// <param name="IsEditable">You may change your details: it's a draft or changes were requested.</param>
public sealed record TeacherApplicationResponse(
    bool Started,
    ApplicationStatus Status,
    bool IsEditable,
    DateTimeOffset? SubmittedAt,
    TeacherStatus TeacherStatus,
    TeacherDetailsResponse? Details,
    IReadOnlyList<TeacherCompetence> Competences,
    IReadOnlyList<ApplicationHistoryItem> History);

internal static class TeacherApplications
{
    public static readonly TeacherApplicationResponse NotStarted =
        new(false, ApplicationStatus.Draft, true, null, TeacherStatus.Applicant, null, [], []);

    public static TeacherApplicationResponse ToResponse(TeacherProfile profile, TeacherApplication application) =>
        new(
            true,
            application.Status,
            application.IsEditable,
            application.SubmittedAt,
            profile.Status,
            profile.HasDetails
                ? new TeacherDetailsResponse(
                    profile.DateOfBirth, profile.CountyCode, profile.PhoneNumber, profile.Bio, profile.YearsOfExperience, profile.TscNumber, profile.Qualifications)
                : null,
            profile.Competences,
            application.History
                .OrderBy(h => h.At)
                .Select(h => new ApplicationHistoryItem(h.Status, h.At, h.ActorUserId == application.TeacherUserId, h.Note))
                .ToList());

    /// <summary>The applicant's profile and open application, created on first use.</summary>
    public static async Task<Result<(TeacherProfile Profile, TeacherApplication Application)>> EditableAsync(
        ICurrentUser current, ITeacherRepository teachers, IClock clock, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Teacher.Key))
        {
            return TeacherErrors.NotATeacher;
        }

        var userId = current.RequiredUserId;
        var profile = await teachers.FindProfileByUserAsync(userId, cancellationToken);
        if (profile is null)
        {
            profile = TeacherProfile.Start(userId);
            teachers.Add(profile);
        }

        var application = await teachers.FindLatestApplicationAsync(userId, cancellationToken);
        if (application is null)
        {
            application = TeacherApplication.Start(userId, clock.UtcNow);
            teachers.Add(application);
        }

        return application.IsEditable ? (profile, application) : ApplicationErrors.NotEditable;
    }
}

// ---------------------------------------------------------------- queries

public sealed record GetMyTeacherApplication : IQuery<TeacherApplicationResponse>;

internal sealed class GetMyTeacherApplicationHandler(ICurrentUser current, ITeacherRepository teachers)
    : IQueryHandler<GetMyTeacherApplication, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(GetMyTeacherApplication query, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Teacher.Key))
        {
            return TeacherErrors.NotATeacher;
        }

        var profile = await teachers.FindProfileByUserAsync(current.RequiredUserId, cancellationToken);
        var application = await teachers.FindLatestApplicationAsync(current.RequiredUserId, cancellationToken);
        return profile is not null && application is not null
            ? TeacherApplications.ToResponse(profile, application)
            : TeacherApplications.NotStarted;
    }
}

// ---------------------------------------------------------------- step 1: details

public sealed record SaveMyTeacherDetails(
    DateOnly DateOfBirth,
    int CountyCode,
    string PhoneNumber,
    string Bio,
    int YearsOfExperience,
    string? TscNumber,
    IReadOnlyList<TeacherQualification> Qualifications) : ICommand<TeacherApplicationResponse>;

internal sealed class SaveMyTeacherDetailsValidator : AbstractValidator<SaveMyTeacherDetails>
{
    public const int MinBioLength = 50;

    public SaveMyTeacherDetailsValidator()
    {
        RuleFor(c => c.CountyCode).Must(c => Counties.Find(c) is not null).WithMessage("Choose your county.");
        RuleFor(c => c.Bio).Cascade(CascadeMode.Stop)
            .Must(b => (b?.Trim().Length ?? 0) >= MinBioLength)
            .WithMessage($"Write at least {MinBioLength} characters about your teaching: what you teach, where and how.")
            .Must(b => b.Trim().Length <= TeacherProfile.MaxBioLength)
            .WithMessage($"Keep it to {TeacherProfile.MaxBioLength} characters.");
        RuleFor(c => c.YearsOfExperience).InclusiveBetween(0, 60).WithMessage("Enter your years of teaching experience, from 0 to 60.");
        RuleFor(c => c.Qualifications).NotNull().Must(q => q.Count <= TeacherProfile.MaxQualifications)
            .WithMessage($"List up to {TeacherProfile.MaxQualifications} qualifications: your highest and most relevant.");
        RuleForEach(c => c.Qualifications).ChildRules(q =>
        {
            q.RuleFor(x => x.Title).Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Enter the qualification, e.g. BEd (Science).")
                .MaximumLength(TeacherProfile.MaxTextLength).WithMessage($"Keep it to {TeacherProfile.MaxTextLength} characters.");
            q.RuleFor(x => x.Institution).Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Enter where you studied.")
                .MaximumLength(TeacherProfile.MaxTextLength).WithMessage($"Keep it to {TeacherProfile.MaxTextLength} characters.");
        });
    }
}

internal sealed class SaveMyTeacherDetailsHandler(ICurrentUser current, ITeacherRepository teachers, IClock clock)
    : ICommandHandler<SaveMyTeacherDetails, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(SaveMyTeacherDetails command, CancellationToken cancellationToken)
    {
        var editable = await TeacherApplications.EditableAsync(current, teachers, clock, cancellationToken);
        if (editable.IsFailure)
        {
            return editable.Error;
        }

        var (profile, application) = editable.Value;
        var updated = profile.UpdateDetails(
            command.DateOfBirth, command.CountyCode, command.PhoneNumber, command.Bio, command.YearsOfExperience, command.TscNumber,
            command.Qualifications, KenyaTime.Today(clock.UtcNow));
        return updated.IsFailure ? updated.Error : TeacherApplications.ToResponse(profile, application);
    }
}

// ---------------------------------------------------------------- step 2: competences

public sealed record SaveMyTeacherCompetences(IReadOnlyList<TeacherCompetence> Competences) : ICommand<TeacherApplicationResponse>;

internal sealed class SaveMyTeacherCompetencesValidator : AbstractValidator<SaveMyTeacherCompetences>
{
    public SaveMyTeacherCompetencesValidator() =>
        RuleFor(c => c.Competences).Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Choose at least one subject you can teach, and the grades.")
            .Must(list => list.Count <= TeacherProfile.MaxCompetences)
            .WithMessage($"Choose up to {TeacherProfile.MaxCompetences} grade and subject pairs: the ones you teach best.")
            .Must(list => list.All(c => CurriculumCatalogue.FindSubject(c.SubjectCode)?.Grades.Contains(c.Grade) == true))
            .WithMessage("Choose subjects offered in each grade.");
}

internal sealed class SaveMyTeacherCompetencesHandler(ICurrentUser current, ITeacherRepository teachers, IClock clock)
    : ICommandHandler<SaveMyTeacherCompetences, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(SaveMyTeacherCompetences command, CancellationToken cancellationToken)
    {
        var editable = await TeacherApplications.EditableAsync(current, teachers, clock, cancellationToken);
        if (editable.IsFailure)
        {
            return editable.Error;
        }

        var (profile, application) = editable.Value;
        if (!profile.HasDetails)
        {
            return TeacherErrors.DetailsFirst;
        }

        profile.SetCompetences(command.Competences);
        return TeacherApplications.ToResponse(profile, application);
    }
}
