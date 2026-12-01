using Phronesis.Application.Abstractions;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Academic;

public interface ICurriculumRepository
{
    Task<Domain.Academic.Curriculum?> FindCurriculumAsync(CancellationToken cancellationToken);

    Task<EducationLevel?> FindLevelAsync(string code, CancellationToken cancellationToken);

    Task<Grade?> FindGradeAsync(int number, CancellationToken cancellationToken);

    Task<Subject?> FindSubjectAsync(string code, CancellationToken cancellationToken);

    Task<Subject?> FindSubjectByIdAsync(Guid id, CancellationToken cancellationToken);

    Task<GradeSubject?> FindOfferingAsync(Guid gradeId, Guid subjectId, CancellationToken cancellationToken);

    Task<GradeSubject?> FindOfferingByIdAsync(Guid id, CancellationToken cancellationToken);

    Task<Strand?> FindStrandAsync(Guid id, CancellationToken cancellationToken);

    Task<SubStrand?> FindSubStrandAsync(Guid id, CancellationToken cancellationToken);

    Task<LearningOutcome?> FindOutcomeAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<EducationLevel>> LevelsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Grade>> GradesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Subject>> SubjectsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Strand>> StrandsAsync(Guid offeringId, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubStrand>> SubStrandsAsync(Guid strandId, CancellationToken cancellationToken);

    Task<IReadOnlyList<LearningOutcome>> OutcomesAsync(Guid subStrandId, CancellationToken cancellationToken);

    /// <summary>Every sub-strand of a subject, across its grades (for prerequisites).</summary>
    Task<IReadOnlyList<SubStrand>> SubStrandsOfSubjectAsync(Guid subjectId, CancellationToken cancellationToken);

    /// <summary>Every sub-strand of a subject with the grade it is taught in.</summary>
    Task<IReadOnlyList<(SubStrand Sub, int Grade)>> SubStrandsWithGradeAsync(Guid subjectId, CancellationToken cancellationToken);

    Task<IReadOnlyList<CurriculumVersion>> VersionsAsync(CancellationToken cancellationToken);

    void Add(AggregateRoot item);
}

// ---------------------------------------------------------------- read models

public sealed record OutcomeNode(Guid Id, string Text, bool IsArchived);

/// <param name="Grade">The grade the prerequisite is taught in.</param>
public sealed record PrerequisiteRef(Guid Id, int Grade, string Number, string Name);

public sealed record SubStrandNode(
    Guid Id, string Number, string Name, int? Lessons, bool IsArchived, IReadOnlyList<PrerequisiteRef> Prerequisites, IReadOnlyList<OutcomeNode> Outcomes);

public sealed record StrandNode(Guid Id, string Number, string Name, bool IsArchived, IReadOnlyList<SubStrandNode> SubStrands);

/// <summary>A subject as taught in one grade: its strands, sub-strands and learning outcomes, in order.</summary>
/// <param name="OfferingId">The grade–subject offering, the parent when reordering strands.</param>
public sealed record SubjectOutline(
    Guid OfferingId, int Grade, string GradeName, string SubjectCode, string SubjectName, bool IsOffered, IReadOnlyList<StrandNode> Strands,
    string? Source = null);

public sealed record LevelItem(string Code, string Name, int SortOrder, bool IsArchived);

/// <param name="Strands">How many strands the grade has for the subject (archived ones included).</param>
public sealed record OfferingItem(string SubjectCode, bool IsArchived, int Strands);

public sealed record GradeItem(int Number, string Name, string LevelCode, int SortOrder, bool IsArchived, IReadOnlyList<OfferingItem> Offerings);

public sealed record SubjectItem(string Code, string Name, int SortOrder, bool IsArchived);

/// <summary>The whole curriculum for the Staff Console, archived items included.</summary>
public sealed record CurriculumOverview(string Name, IReadOnlyList<LevelItem> Levels, IReadOnlyList<GradeItem> Grades, IReadOnlyList<SubjectItem> Subjects);

/// <summary>Read side (Infrastructure). Public outlines are cached until the curriculum changes.</summary>
public interface ICurriculumReader
{
    Task<SubjectOutline?> OutlineAsync(int grade, string subjectCode, bool includeArchived, CancellationToken cancellationToken);

    Task<CurriculumOverview> OverviewAsync(CancellationToken cancellationToken);
}

public static class CurriculumErrors
{
    public static readonly Error NotFound = Error.NotFound("curriculum.not_found", "There is no such item in the curriculum.");

    public static readonly Error NotOffered = Error.NotFound("curriculum.not_offered", "That grade doesn't offer that subject.");

    public static Error Taken(string what) => Error.Conflict("curriculum.taken", $"{what} is already used here. Choose another.");

    public static readonly Error WrongSiblings = Error.Conflict(
        "curriculum.reorder_mismatch", "The list has changed since you opened it. Refresh and try again.");

    public static readonly ValidationError PrerequisitesInvalid = new(new Dictionary<string, string[]>
    {
        ["prerequisites"] = ["Prerequisites must be other sub-strands of the same subject, without going round in a circle."],
    });
}

// ---------------------------------------------------------------- public queries

public sealed record GetSubjectOutline(int Grade, string SubjectCode) : IQuery<SubjectOutline>;

internal sealed class GetSubjectOutlineHandler(ICurriculumReader reader) : IQueryHandler<GetSubjectOutline, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(GetSubjectOutline query, CancellationToken cancellationToken) =>
        await reader.OutlineAsync(query.Grade, query.SubjectCode, includeArchived: false, cancellationToken) is { IsOffered: true } outline
            ? outline
            : CurriculumErrors.NotOffered;
}

// ---------------------------------------------------------------- staff queries

public sealed record GetCurriculumOverview : IQuery<CurriculumOverview>;

internal sealed class GetCurriculumOverviewHandler(ICurriculumReader reader) : IQueryHandler<GetCurriculumOverview, CurriculumOverview>
{
    public async Task<Result<CurriculumOverview>> Handle(GetCurriculumOverview query, CancellationToken cancellationToken) =>
        await reader.OverviewAsync(cancellationToken);
}

public sealed record GetSubjectOutlineForEditing(int Grade, string SubjectCode) : IQuery<SubjectOutline>;

internal sealed class GetSubjectOutlineForEditingHandler(ICurriculumReader reader) : IQueryHandler<GetSubjectOutlineForEditing, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(GetSubjectOutlineForEditing query, CancellationToken cancellationToken) =>
        await reader.OutlineAsync(query.Grade, query.SubjectCode, includeArchived: true, cancellationToken) is { } outline
            ? outline
            : CurriculumErrors.NotOffered;
}
