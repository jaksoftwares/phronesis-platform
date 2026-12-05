using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Application.Learning;

/// <summary>Finds learners, and the teachers who could be assigned to them, for the Staff Console (D-033).</summary>
public interface ILearnerDirectory
{
    /// <summary>By name, email or admission number, in name order.</summary>
    Task<PagedResult<LearnerListItem>> SearchAsync(string? search, int? grade, PageRequest page, CancellationToken cancellationToken);

    Task<LearnerListItem?> FindAsync(Guid learnerId, CancellationToken cancellationToken);

    /// <summary>Active teachers who teach <paramref name="subjectCode"/> in <paramref name="grade"/>, in name order.</summary>
    Task<IReadOnlyList<QualifiedTeacher>> QualifiedTeachersAsync(int grade, string subjectCode, CancellationToken cancellationToken);
}

/// <param name="TeachersAssigned">How many active teacher assignments the learner has, across subjects.</param>
public sealed record LearnerListItem(
    Guid Id, string Name, string Email, string AdmissionNumber, int Grade, IReadOnlyList<string> SubjectCodes, LearnerStatus Status, int TeachersAssigned);

/// <param name="LearnersAssigned">How many learners the teacher is assigned to now, across subjects: a guide to their load.</param>
public sealed record QualifiedTeacher(Guid UserId, string Name, int LearnersAssigned);

public sealed record ListLearners(string? Search, int? Grade, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<LearnerListItem>>;

internal sealed class ListLearnersHandler(ILearnerDirectory directory) : IQueryHandler<ListLearners, PagedResult<LearnerListItem>>
{
    public async Task<Result<PagedResult<LearnerListItem>>> Handle(ListLearners query, CancellationToken cancellationToken) =>
        Result.Success(await directory.SearchAsync(
            string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), query.Grade, new PageRequest(query.Page, query.Size), cancellationToken));
}

public sealed record GetLearner(Guid LearnerId) : IQuery<LearnerListItem>;

internal sealed class GetLearnerHandler(ILearnerDirectory directory) : IQueryHandler<GetLearner, LearnerListItem>
{
    public async Task<Result<LearnerListItem>> Handle(GetLearner query, CancellationToken cancellationToken) =>
        await directory.FindAsync(query.LearnerId, cancellationToken) is { } learner ? learner : ProgressErrors.NotFound;
}

/// <summary>The teachers who could take a learner for a subject: active, and teaching it in the learner's grade.</summary>
public sealed record ListQualifiedTeachers(Guid LearnerId, string SubjectCode) : IQuery<IReadOnlyList<QualifiedTeacher>>;

internal sealed class ListQualifiedTeachersHandler(ILearnerDirectory directory) : IQueryHandler<ListQualifiedTeachers, IReadOnlyList<QualifiedTeacher>>
{
    public async Task<Result<IReadOnlyList<QualifiedTeacher>>> Handle(ListQualifiedTeachers query, CancellationToken cancellationToken)
    {
        if (await directory.FindAsync(query.LearnerId, cancellationToken) is not { } learner)
        {
            return ProgressErrors.NotFound;
        }

        return Result.Success(await directory.QualifiedTeachersAsync(learner.Grade, query.SubjectCode?.Trim() ?? string.Empty, cancellationToken));
    }
}
