using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Academic;

/// <summary>
/// The academic structure is data, not code (backend foundation §10): curricula, school levels, grades,
/// subjects and which subjects each grade offers are rows staff manage. Items are archived, never deleted,
/// so learners, teachers and content that refer to them keep a meaningful reference.
/// </summary>
public static partial class CurriculumRules
{
    public const int MaxNameLength = 120;
    public const int MaxCodeLength = 60;

    /// <summary>Stable identifiers other modules store (e.g. a learner's subjects): lower case, digits and underscores.</summary>
    public static bool IsValidCode(string? code) => code is not null && code.Length <= MaxCodeLength && CodeFormat().IsMatch(code);

    public static Result<string> Name(string? name, string field = "name")
    {
        var trimmed = name?.Trim() ?? string.Empty;
        return trimmed.Length is > 0 and <= MaxNameLength
            ? trimmed
            : Result.Failure<string>(new ValidationError(new Dictionary<string, string[]>
            {
                [field] = [$"Enter a name of up to {MaxNameLength} characters."],
            }));
    }

    public static Result<string> Code(string? code) =>
        IsValidCode(code)
            ? code!
            : Result.Failure<string>(new ValidationError(new Dictionary<string, string[]>
            {
                ["code"] = ["Use lower-case letters, digits and underscores, starting with a letter, e.g. integrated_science."],
            }));

    [GeneratedRegex("^[a-z][a-z0-9_]{1,59}$")]
    private static partial Regex CodeFormat();
}

/// <summary>Common behaviour of every item in the taxonomy: a display name, a place in its list, and archiving.</summary>
public abstract class CurriculumItem : AggregateRoot
{
    public string Name { get; protected set; } = string.Empty;

    /// <summary>Position among its siblings; lists are shown in this order.</summary>
    public int SortOrder { get; protected set; }

    /// <summary>Hidden from new choices; kept for everything that already refers to it.</summary>
    public bool IsArchived { get; protected set; }

    public Result Rename(string name)
    {
        var checkedName = CurriculumRules.Name(name);
        if (checkedName.IsFailure)
        {
            return Result.Failure(checkedName.Error);
        }

        Name = checkedName.Value;
        return Result.Success();
    }

    public void MoveTo(int sortOrder) => SortOrder = sortOrder;

    public void Archive() => IsArchived = true;

    public void Restore() => IsArchived = false;
}

/// <summary>A curriculum, e.g. Kenya's Competency-Based Curriculum. More can be added later without code changes.</summary>
public sealed class Curriculum : CurriculumItem
{
    private Curriculum()
    {
    }

    public string Code { get; private set; } = string.Empty;

    public static Result<Curriculum> Create(string code, string name, int sortOrder)
    {
        var c = CurriculumRules.Code(code);
        var n = CurriculumRules.Name(name);
        if (c.IsFailure)
        {
            return c.Error;
        }

        return n.IsFailure ? n.Error : new Curriculum { Code = c.Value, Name = n.Value, SortOrder = sortOrder };
    }
}

/// <summary>A school level within a curriculum, e.g. Junior School (Grades 7–9).</summary>
public sealed class EducationLevel : CurriculumItem
{
    private EducationLevel()
    {
    }

    public Guid CurriculumId { get; private set; }

    public string Code { get; private set; } = string.Empty;

    public static Result<EducationLevel> Create(Guid curriculumId, string code, string name, int sortOrder)
    {
        var c = CurriculumRules.Code(code);
        var n = CurriculumRules.Name(name);
        if (c.IsFailure)
        {
            return c.Error;
        }

        return n.IsFailure ? n.Error : new EducationLevel { CurriculumId = curriculumId, Code = c.Value, Name = n.Value, SortOrder = sortOrder };
    }
}

/// <summary>A grade. Its number is what other modules store (a learner's grade), and never changes.</summary>
public sealed class Grade : CurriculumItem
{
    public const int MinNumber = 1;
    public const int MaxNumber = 13;

    private Grade()
    {
    }

    public Guid CurriculumId { get; private set; }

    public Guid LevelId { get; private set; }

    public int Number { get; private set; }

    public static Result<Grade> Create(Guid curriculumId, Guid levelId, int number, string name, int sortOrder)
    {
        if (number is < MinNumber or > MaxNumber)
        {
            return new ValidationError(new Dictionary<string, string[]> { ["number"] = [$"Use a grade number from {MinNumber} to {MaxNumber}."] });
        }

        var n = CurriculumRules.Name(name);
        return n.IsFailure ? n.Error : new Grade { CurriculumId = curriculumId, LevelId = levelId, Number = number, Name = n.Value, SortOrder = sortOrder };
    }

    public void MoveToLevel(Guid levelId) => LevelId = levelId;
}

/// <summary>A subject (learning area). Its code is the stable ID other modules store (D-021).</summary>
public sealed class Subject : CurriculumItem
{
    private Subject()
    {
    }

    public Guid CurriculumId { get; private set; }

    public string Code { get; private set; } = string.Empty;

    public static Result<Subject> Create(Guid curriculumId, string code, string name, int sortOrder)
    {
        var c = CurriculumRules.Code(code);
        var n = CurriculumRules.Name(name);
        if (c.IsFailure)
        {
            return c.Error;
        }

        return n.IsFailure ? n.Error : new Subject { CurriculumId = curriculumId, Code = c.Value, Name = n.Value, SortOrder = sortOrder };
    }
}

/// <summary>A grade offers a subject. Archiving it stops new choices of that subject in that grade only.</summary>
public sealed class GradeSubject : AggregateRoot
{
    private GradeSubject()
    {
    }

    public Guid GradeId { get; private set; }

    public Guid SubjectId { get; private set; }

    public bool IsArchived { get; private set; }

    public static GradeSubject Offer(Guid gradeId, Guid subjectId) => new() { GradeId = gradeId, SubjectId = subjectId };

    public void Archive() => IsArchived = true;

    public void Restore() => IsArchived = false;
}
