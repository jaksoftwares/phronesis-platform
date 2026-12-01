using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Application.People;

public interface IPeopleRepository
{
    Task<LearnerProfile?> FindLearnerByUserAsync(Guid userId, CancellationToken cancellationToken);

    Task<GuardianProfile?> FindGuardianByUserAsync(Guid userId, CancellationToken cancellationToken);

    void Add(LearnerProfile profile);

    void Add(GuardianProfile profile);
}

/// <summary>Issues admission numbers from a database sequence, so none is ever repeated.</summary>
public interface IAdmissionNumbers
{
    /// <summary>E.g. <c>PH26-000123</c>: the year of issue in Kenya, then a running number.</summary>
    Task<string> NextAsync(DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>Kenya is the platform's only time zone (EAT, UTC+3, no daylight saving).</summary>
public static class KenyaTime
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(3);

    public static DateOnly Today(DateTimeOffset utcNow) => DateOnly.FromDateTime(utcNow.ToOffset(Offset).DateTime);
}

public static class PeopleErrors
{
    public static readonly Error NotALearner =
        Error.Forbidden("people.not_a_learner", "Only learner accounts have learner details.");

    public static readonly Error NotAGuardian =
        Error.Forbidden("people.not_a_guardian", "Only parent and guardian accounts have guardian details.");

    public static readonly Error NoProfile =
        Error.NotFound("people.no_profile", "These details haven't been filled in yet.");
}

// ---------------------------------------------------------------- reference data

public sealed record SubjectResponse(string Code, string Name);

public sealed record GradeResponse(int Number, string Name, SchoolLevel Level, IReadOnlyList<SubjectResponse> Subjects);

/// <summary>Counties, grades and each grade's subjects, for the onboarding forms.</summary>
public sealed record ReferenceDataResponse(IReadOnlyList<County> Counties, IReadOnlyList<GradeResponse> Grades);

public sealed record GetReferenceData : IQuery<ReferenceDataResponse>;

internal sealed class GetReferenceDataHandler : IQueryHandler<GetReferenceData, ReferenceDataResponse>
{
    private static readonly ReferenceDataResponse Data = new(
        Counties.All,
        CurriculumCatalogue.Grades
            .Select(g => new GradeResponse(g.Number, g.Name, g.Level, CurriculumCatalogue.SubjectsFor(g.Number).Select(s => new SubjectResponse(s.Code, s.Name)).ToList()))
            .ToList());

    public Task<Result<ReferenceDataResponse>> Handle(GetReferenceData query, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(Data));
}

// ---------------------------------------------------------------- learner

/// <param name="Id">The canonical learner ID.</param>
/// <param name="NeedsGuardianConsent">Under 18 with no linked guardian who has given consent (D-020): purchases and live classes wait.</param>
public sealed record LearnerProfileResponse(
    Guid Id, string AdmissionNumber, DateOnly DateOfBirth, int Grade, int CountyCode, IReadOnlyList<string> Subjects, LearnerStatus Status, bool IsMinor,
    bool NeedsGuardianConsent);

public sealed record GetMyLearnerProfile : IQuery<LearnerProfileResponse>;

internal sealed class GetMyLearnerProfileHandler(ICurrentUser current, IPeopleRepository people, GuardianConsent consent, IClock clock)
    : IQueryHandler<GetMyLearnerProfile, LearnerProfileResponse>
{
    public async Task<Result<LearnerProfileResponse>> Handle(GetMyLearnerProfile query, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Learner.Key))
        {
            return PeopleErrors.NotALearner;
        }

        return await people.FindLearnerByUserAsync(current.RequiredUserId, cancellationToken) is { } p
            ? await LearnerProfiles.ToResponseAsync(p, KenyaTime.Today(clock.UtcNow), consent, cancellationToken)
            : PeopleErrors.NoProfile;
    }
}

/// <summary>Creates the learner's details at onboarding, or updates them later. The admission number is issued once.</summary>
public sealed record SaveMyLearnerProfile(DateOnly DateOfBirth, int Grade, int CountyCode, IReadOnlyList<string> Subjects)
    : ICommand<LearnerProfileResponse>;

internal sealed class SaveMyLearnerProfileValidator : AbstractValidator<SaveMyLearnerProfile>
{
    public SaveMyLearnerProfileValidator()
    {
        RuleFor(c => c.Grade).Must(g => CurriculumCatalogue.FindGrade(g) is not null).WithMessage("Choose a grade from 7 to 12.");
        RuleFor(c => c.CountyCode).Must(c => Counties.Find(c) is not null).WithMessage("Choose your county.");
        RuleFor(c => c.Subjects).Cascade(CascadeMode.Stop).NotEmpty().WithMessage("Choose at least one subject.")
            .Must((c, subjects) => subjects.All(code => CurriculumCatalogue.FindSubject(code)?.Grades.Contains(c.Grade) == true))
            .WithMessage("Choose subjects offered in your grade.");
    }
}

internal sealed class SaveMyLearnerProfileHandler(
    ICurrentUser current, IPeopleRepository people, IAdmissionNumbers admissionNumbers, GuardianConsent consent, IClock clock)
    : ICommandHandler<SaveMyLearnerProfile, LearnerProfileResponse>
{
    public async Task<Result<LearnerProfileResponse>> Handle(SaveMyLearnerProfile command, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Learner.Key))
        {
            return PeopleErrors.NotALearner;
        }

        var now = clock.UtcNow;
        var today = KenyaTime.Today(now);
        if (await people.FindLearnerByUserAsync(current.RequiredUserId, cancellationToken) is { } existing)
        {
            var updated = existing.Update(command.DateOfBirth, command.Grade, command.CountyCode, command.Subjects, today);
            return updated.IsFailure ? updated.Error : await LearnerProfiles.ToResponseAsync(existing, today, consent, cancellationToken);
        }

        var created = LearnerProfile.Create(
            current.RequiredUserId, await admissionNumbers.NextAsync(now, cancellationToken), command.DateOfBirth, command.Grade, command.CountyCode, command.Subjects, now, today);
        if (created.IsFailure)
        {
            return created.Error;
        }

        people.Add(created.Value);
        return await LearnerProfiles.ToResponseAsync(created.Value, today, consent, cancellationToken);
    }
}

internal static class LearnerProfiles
{
    public static async Task<LearnerProfileResponse> ToResponseAsync(LearnerProfile p, DateOnly today, GuardianConsent consent, CancellationToken cancellationToken) =>
        new(p.Id, p.AdmissionNumber, p.DateOfBirth, p.Grade, p.CountyCode, p.SubjectCodes, p.Status, p.IsMinorOn(today),
            await consent.CheckAsync(p, today, cancellationToken) is not null);
}

// ---------------------------------------------------------------- guardian

public sealed record GuardianProfileResponse(int CountyCode, string PhoneNumber);

public sealed record GetMyGuardianProfile : IQuery<GuardianProfileResponse>;

internal sealed class GetMyGuardianProfileHandler(ICurrentUser current, IPeopleRepository people)
    : IQueryHandler<GetMyGuardianProfile, GuardianProfileResponse>
{
    public async Task<Result<GuardianProfileResponse>> Handle(GetMyGuardianProfile query, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Guardian.Key))
        {
            return PeopleErrors.NotAGuardian;
        }

        return await people.FindGuardianByUserAsync(current.RequiredUserId, cancellationToken) is { } p
            ? new GuardianProfileResponse(p.CountyCode, p.PhoneNumber)
            : PeopleErrors.NoProfile;
    }
}

public sealed record SaveMyGuardianProfile(int CountyCode, string PhoneNumber) : ICommand<GuardianProfileResponse>;

internal sealed class SaveMyGuardianProfileValidator : AbstractValidator<SaveMyGuardianProfile>
{
    public SaveMyGuardianProfileValidator() =>
        RuleFor(c => c.CountyCode).Must(c => Counties.Find(c) is not null).WithMessage("Choose your county.");
}

internal sealed class SaveMyGuardianProfileHandler(ICurrentUser current, IPeopleRepository people)
    : ICommandHandler<SaveMyGuardianProfile, GuardianProfileResponse>
{
    public async Task<Result<GuardianProfileResponse>> Handle(SaveMyGuardianProfile command, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Guardian.Key))
        {
            return PeopleErrors.NotAGuardian;
        }

        if (await people.FindGuardianByUserAsync(current.RequiredUserId, cancellationToken) is { } existing)
        {
            var updated = existing.Update(command.CountyCode, command.PhoneNumber);
            return updated.IsFailure ? updated.Error : new GuardianProfileResponse(existing.CountyCode, existing.PhoneNumber);
        }

        var created = GuardianProfile.Create(current.RequiredUserId, command.CountyCode, command.PhoneNumber);
        if (created.IsFailure)
        {
            return created.Error;
        }

        people.Add(created.Value);
        return new GuardianProfileResponse(created.Value.CountyCode, created.Value.PhoneNumber);
    }
}

/// <summary>Which onboarding details a signed-in person still has to give, shown before anything else.</summary>
public static class ProfilesToComplete
{
    public const string Learner = "learner";
    public const string Guardian = "guardian";

    public static async Task<IReadOnlyList<string>> ForAsync(Guid userId, IReadOnlyCollection<string> roles, IPeopleRepository people, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(people);
        var needed = new List<string>();
        if (roles.Contains(Authorization.Roles.Learner.Key) && await people.FindLearnerByUserAsync(userId, cancellationToken) is null)
        {
            needed.Add(Learner);
        }

        if (roles.Contains(Authorization.Roles.Guardian.Key) && await people.FindGuardianByUserAsync(userId, cancellationToken) is null)
        {
            needed.Add(Guardian);
        }

        return needed;
    }
}
