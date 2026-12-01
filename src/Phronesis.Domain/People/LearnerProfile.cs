using Phronesis.Domain.Common;

namespace Phronesis.Domain.People;

public enum Curriculum
{
    /// <summary>Kenya's Competency-Based Curriculum.</summary>
    Cbc,
}

public enum LearnerStatus
{
    Active,

    /// <summary>Has left the homeschool. The record stays, for history and reports.</summary>
    Withdrawn,
}

/// <summary>
/// A learner. Its <see cref="Entity.Id"/> is the one canonical learner ID that every other module refers
/// to (audit finding H-02), and the admission number is its human-readable form. The account that signs
/// in is referred to by ID only; county codes, grades and subject codes come from catalogues the
/// application checks.
/// </summary>
public sealed class LearnerProfile : AggregateRoot
{
    /// <summary>The youngest age accepted; Junior School starts at about 12.</summary>
    public const int MinimumAge = 8;

    private readonly List<string> _subjectCodes = [];

    private LearnerProfile()
    {
    }

    private LearnerProfile(Guid userId, string admissionNumber)
    {
        UserId = userId;
        AdmissionNumber = admissionNumber;
        Curriculum = Curriculum.Cbc;
        Status = LearnerStatus.Active;
    }

    public Guid UserId { get; private set; }

    /// <summary>Issued once, e.g. <c>PH26-000123</c>, and never reused.</summary>
    public string AdmissionNumber { get; private set; } = string.Empty;

    public DateOnly DateOfBirth { get; private set; }

    public Curriculum Curriculum { get; private set; }

    /// <summary>7 to 12.</summary>
    public int Grade { get; private set; }

    /// <summary>Official county code, 1 (Mombasa) to 47 (Nairobi City).</summary>
    public int CountyCode { get; private set; }

    public IReadOnlyList<string> SubjectCodes => _subjectCodes.AsReadOnly();

    public LearnerStatus Status { get; private set; }

    /// <param name="today">The date in Kenya at <paramref name="at"/>, for the age check.</param>
    public static Result<LearnerProfile> Create(
        Guid userId, string admissionNumber, DateOnly dateOfBirth, int grade, int countyCode, IEnumerable<string> subjectCodes, DateTimeOffset at, DateOnly today)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A learner profile belongs to an account.", nameof(userId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(admissionNumber);
        var profile = new LearnerProfile(userId, admissionNumber);
        var updated = profile.Update(dateOfBirth, grade, countyCode, subjectCodes, today);
        if (updated.IsFailure)
        {
            return updated.Error;
        }

        profile.Raise(new LearnerProfileCreated(profile.Id, userId, at));
        return profile;
    }

    public Result Update(DateOnly dateOfBirth, int grade, int countyCode, IEnumerable<string> subjectCodes, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(subjectCodes);
        var subjects = subjectCodes.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var errors = new Dictionary<string, string[]>();
        if (dateOfBirth > today.AddYears(-MinimumAge) || dateOfBirth < today.AddYears(-100))
        {
            errors["dateOfBirth"] = ["Check the date of birth."];
        }

        if (subjects.Count == 0)
        {
            errors["subjects"] = ["Choose at least one subject."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        DateOfBirth = dateOfBirth;
        Grade = grade;
        CountyCode = countyCode;
        _subjectCodes.Clear();
        _subjectCodes.AddRange(subjects);
        return Result.Success();
    }

    /// <summary>Age in whole years on <paramref name="today"/>.</summary>
    public int AgeOn(DateOnly today)
    {
        var age = today.Year - DateOfBirth.Year;
        return DateOfBirth.AddYears(age) > today ? age - 1 : age;
    }

    /// <summary>Under 18: purchases and live classes need a consenting guardian (D-020).</summary>
    public bool IsMinorOn(DateOnly today) => AgeOn(today) < 18;
}

public sealed record LearnerProfileCreated(Guid LearnerId, Guid UserId, DateTimeOffset At) : DomainEvent(At);
