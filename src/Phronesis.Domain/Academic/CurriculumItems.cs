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

    /// <summary>How KICD numbers strands and sub-strands, e.g. <c>1.0</c>, <c>1.2</c>, <c>3.1.2</c>.</summary>
    public static Result<string> Number(string? number, string field = "number")
    {
        var trimmed = number?.Trim() ?? string.Empty;
        return NumberFormat().IsMatch(trimmed)
            ? trimmed
            : Result.Failure<string>(new ValidationError(new Dictionary<string, string[]>
            {
                [field] = ["Use the number from the curriculum design, e.g. 1.0 for a strand or 1.2 for a sub-strand."],
            }));
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{1,59}$")]
    private static partial Regex CodeFormat();

    [GeneratedRegex(@"^\d{1,2}(\.\d{1,2}){1,2}$")]
    private static partial Regex NumberFormat();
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
        Changed();
        return Result.Success();
    }

    public void MoveTo(int sortOrder)
    {
        SortOrder = sortOrder;
        Changed();
    }

    public void Archive()
    {
        IsArchived = true;
        Changed();
    }

    public void Restore()
    {
        IsArchived = false;
        Changed();
    }

    /// <summary>A new item: raise the change so cached reads include it.</summary>
    protected static T Announce<T>(T item)
        where T : CurriculumItem
    {
        ArgumentNullException.ThrowIfNull(item);
        item.Changed();
        return item;
    }

    /// <summary>One event per item per transaction is enough to refresh the cached curriculum.</summary>
    protected void Changed()
    {
        if (!DomainEvents.OfType<CurriculumChanged>().Any())
        {
            Raise(new CurriculumChanged(DateTimeOffset.UtcNow));
        }
    }
}

/// <summary>Something in the curriculum changed; cached reads are refreshed.</summary>
public sealed record CurriculumChanged(DateTimeOffset At) : DomainEvent(At);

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

        return n.IsFailure ? n.Error : Announce(new EducationLevel { CurriculumId = curriculumId, Code = c.Value, Name = n.Value, SortOrder = sortOrder });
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
        return n.IsFailure ? n.Error : Announce(new Grade { CurriculumId = curriculumId, LevelId = levelId, Number = number, Name = n.Value, SortOrder = sortOrder });
    }

    public void MoveToLevel(Guid levelId)
    {
        LevelId = levelId;
        Changed();
    }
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

        return n.IsFailure ? n.Error : Announce(new Subject { CurriculumId = curriculumId, Code = c.Value, Name = n.Value, SortOrder = sortOrder });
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

    public const int MaxSourceLength = 300;

    /// <summary>Where this grade's outline for the subject comes from, e.g. the KICD curriculum design (D-023).</summary>
    public string? Source { get; private set; }

    public void SetSource(string? source)
    {
        var trimmed = string.IsNullOrWhiteSpace(source) ? null : source.Trim()[..Math.Min(source.Trim().Length, MaxSourceLength)];
        if (trimmed != Source)
        {
            Source = trimmed;
            Raise(new CurriculumChanged(DateTimeOffset.UtcNow));
        }
    }

    public static GradeSubject Offer(Guid gradeId, Guid subjectId)
    {
        var offering = new GradeSubject { GradeId = gradeId, SubjectId = subjectId };
        offering.Raise(new CurriculumChanged(DateTimeOffset.UtcNow));
        return offering;
    }

    public void Archive()
    {
        IsArchived = true;
        Raise(new CurriculumChanged(DateTimeOffset.UtcNow));
    }

    public void Restore()
    {
        IsArchived = false;
        Raise(new CurriculumChanged(DateTimeOffset.UtcNow));
    }
}

/// <summary>A strand of a subject in one grade (KICD: e.g. "1.0 Listening and Speaking").</summary>
public sealed class Strand : CurriculumItem
{
    private Strand()
    {
    }

    /// <summary>The grade–subject offering it belongs to.</summary>
    public Guid OfferingId { get; private set; }

    /// <summary>The design's number, e.g. <c>1.0</c>. Unique within the offering.</summary>
    public string Number { get; private set; } = string.Empty;

    public static Result<Strand> Create(Guid offeringId, string number, string name, int sortOrder)
    {
        var num = CurriculumRules.Number(number);
        var n = CurriculumRules.Name(name);
        if (num.IsFailure)
        {
            return num.Error;
        }

        if (n.IsFailure)
        {
            return n.Error;
        }

        var strand = new Strand { OfferingId = offeringId, Number = num.Value, Name = n.Value, SortOrder = sortOrder };
        strand.Changed();
        return strand;
    }

    public Result Renumber(string number)
    {
        var num = CurriculumRules.Number(number);
        if (num.IsFailure)
        {
            return Result.Failure(num.Error);
        }

        Number = num.Value;
        Changed();
        return Result.Success();
    }
}

/// <summary>A sub-strand (topic) within a strand, with its suggested lessons and prerequisites.</summary>
public sealed class SubStrand : CurriculumItem
{
    public const int MaxLessons = 200;
    public const int MaxPrerequisites = 20;

    private readonly List<Guid> _prerequisites = [];

    private SubStrand()
    {
    }

    public Guid StrandId { get; private set; }

    /// <summary>The design's number, e.g. <c>1.2</c>. Unique within the strand.</summary>
    public string Number { get; private set; } = string.Empty;

    /// <summary>Suggested number of lessons, from the curriculum design.</summary>
    public int? Lessons { get; private set; }

    /// <summary>Sub-strands a learner should cover first (same subject, any grade).</summary>
    public IReadOnlyList<Guid> Prerequisites => _prerequisites.AsReadOnly();

    public static Result<SubStrand> Create(Guid strandId, string number, string name, int? lessons, int sortOrder)
    {
        var num = CurriculumRules.Number(number);
        var n = CurriculumRules.Name(name);
        if (num.IsFailure)
        {
            return num.Error;
        }

        if (n.IsFailure)
        {
            return n.Error;
        }

        var sub = new SubStrand { StrandId = strandId, Number = num.Value, Name = n.Value, SortOrder = sortOrder };
        var l = sub.SetLessons(lessons);
        return l.IsFailure ? l.Error : sub;
    }

    public Result Renumber(string number)
    {
        var num = CurriculumRules.Number(number);
        if (num.IsFailure)
        {
            return Result.Failure(num.Error);
        }

        Number = num.Value;
        Changed();
        return Result.Success();
    }

    public Result SetLessons(int? lessons)
    {
        if (lessons is < 0 or > MaxLessons)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["lessons"] = [$"Enter the suggested number of lessons, from 0 to {MaxLessons}, or leave it blank."],
            }));
        }

        Lessons = lessons;
        Changed();
        return Result.Success();
    }

    /// <summary>Replaces the prerequisites. The caller checks they belong to the same subject and form no cycle.</summary>
    public Result SetPrerequisites(IEnumerable<Guid> prerequisites)
    {
        ArgumentNullException.ThrowIfNull(prerequisites);
        var list = prerequisites.Distinct().ToList();
        if (list.Contains(Id) || list.Count > MaxPrerequisites)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["prerequisites"] = [$"Choose up to {MaxPrerequisites} other sub-strands."],
            }));
        }

        _prerequisites.Clear();
        _prerequisites.AddRange(list);
        Changed();
        return Result.Success();
    }
}

/// <summary>A specific learning outcome of a sub-strand ("By the end of the sub-strand, the learner should be able to …").</summary>
public sealed class LearningOutcome : AggregateRoot
{
    public const int MaxTextLength = 1000;

    private LearningOutcome()
    {
    }

    public Guid SubStrandId { get; private set; }

    public string Text { get; private set; } = string.Empty;

    public int SortOrder { get; private set; }

    public bool IsArchived { get; private set; }

    public static Result<LearningOutcome> Create(Guid subStrandId, string text, int sortOrder)
    {
        var outcome = new LearningOutcome { SubStrandId = subStrandId, SortOrder = sortOrder };
        var t = outcome.Reword(text);
        return t.IsFailure ? t.Error : outcome;
    }

    public Result Reword(string text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaxTextLength)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["text"] = [$"Write the learning outcome, up to {MaxTextLength} characters."],
            }));
        }

        Text = trimmed;
        Changed();
        return Result.Success();
    }

    public void MoveTo(int sortOrder)
    {
        SortOrder = sortOrder;
        Changed();
    }

    public void Archive()
    {
        IsArchived = true;
        Changed();
    }

    public void Restore()
    {
        IsArchived = false;
        Changed();
    }

    private void Changed()
    {
        if (!DomainEvents.OfType<CurriculumChanged>().Any())
        {
            Raise(new CurriculumChanged(DateTimeOffset.UtcNow));
        }
    }
}

/// <summary>
/// A recorded state of the curriculum: each spreadsheet import makes a new version, with who at Phronesis
/// approved the content (D-023), the file it came from and what it changed.
/// </summary>
public sealed class CurriculumVersion : AggregateRoot
{
    public const int MaxApproverLength = 120;
    public const int MaxNotesLength = 2000;

    private CurriculumVersion()
    {
    }

    public Guid CurriculumId { get; private set; }

    /// <summary>1, 2, 3…</summary>
    public int Number { get; private set; }

    /// <summary>The person at Phronesis who approved the content, as they wish to be named.</summary>
    public string ApprovedBy { get; private set; } = string.Empty;

    public DateOnly ApprovedOn { get; private set; }

    public string? Notes { get; private set; }

    public string FileName { get; private set; } = string.Empty;

    public string FileSha256 { get; private set; } = string.Empty;

    public Guid ImportedBy { get; private set; }

    public DateTimeOffset ImportedAt { get; private set; }

    public int Added { get; private set; }

    public int Changed { get; private set; }

    public int Archived { get; private set; }

    public static Result<CurriculumVersion> Record(
        Guid curriculumId, int number, string approvedBy, DateOnly approvedOn, string? notes, string fileName, string fileSha256,
        Guid importedBy, DateTimeOffset importedAt, int added, int changed, int archived)
    {
        var approver = approvedBy?.Trim() ?? string.Empty;
        var errors = new Dictionary<string, string[]>();
        if (approver.Length is 0 or > MaxApproverLength)
        {
            errors["approvedBy"] = ["Name the person at Phronesis who approved this content."];
        }

        if (approvedOn > DateOnly.FromDateTime(importedAt.UtcDateTime).AddDays(1))
        {
            errors["approvedOn"] = ["The approval date can't be in the future."];
        }

        if (notes?.Length > MaxNotesLength)
        {
            errors["notes"] = [$"Keep the notes to {MaxNotesLength} characters."];
        }

        if (errors.Count > 0)
        {
            return new ValidationError(errors);
        }

        return new CurriculumVersion
        {
            CurriculumId = curriculumId,
            Number = number,
            ApprovedBy = approver,
            ApprovedOn = approvedOn,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
            FileName = fileName,
            FileSha256 = fileSha256,
            ImportedBy = importedBy,
            ImportedAt = importedAt,
            Added = added,
            Changed = changed,
            Archived = archived,
        };
    }
}
