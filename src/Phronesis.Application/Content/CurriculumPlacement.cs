using Phronesis.Application.Academic;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Content;

/// <summary>A classification after tidying: duplicates removed, subject codes trimmed.</summary>
public sealed record Placement(IReadOnlyList<int> Grades, IReadOnlyList<string> Subjects, IReadOnlyList<Guid> Topics, IReadOnlyList<Guid> Objectives);

/// <summary>
/// Checks a classification against the curriculum, the same way for resources and questions: each grade is in
/// the curriculum; each subject is offered in at least one of the grades; each sub-strand belongs to a chosen
/// grade and subject; each learning outcome to a chosen sub-strand. Archived curriculum items can't be chosen.
/// </summary>
public sealed class CurriculumPlacement(ICurriculumCatalogue catalogue, IClassificationLookup lookup)
{
    public static Placement Tidy(IEnumerable<int>? grades, IEnumerable<string?>? subjects, IEnumerable<Guid>? topics, IEnumerable<Guid>? objectives) =>
        new(
            (grades ?? []).Distinct().ToList(),
            (subjects ?? []).Select(s => s?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList(),
            (topics ?? []).Distinct().ToList(),
            (objectives ?? []).Distinct().ToList());

    public async Task<Result> CheckAsync(Placement placement, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(placement);
        var (grades, subjects, topics, objectives) = (placement.Grades, placement.Subjects, placement.Topics, placement.Objectives);
        var snapshot = await catalogue.CurrentAsync(ct);
        foreach (var grade in grades.Where(g => !snapshot.IsOpenGrade(g)))
        {
            return Result.Failure(ContentErrors.Invalid("grades", $"Grade {grade} isn't in the curriculum."));
        }

        foreach (var code in subjects)
        {
            if (!grades.Any(g => snapshot.IsOffered(g, code)))
            {
                var name = snapshot.FindSubject(code)?.Name ?? code;
                return Result.Failure(ContentErrors.Invalid("subjects", grades.Count == 0
                    ? "Choose the grades first: a subject is classified within a grade."
                    : $"{name} isn't offered in the chosen grades."));
            }
        }

        if (topics.Count > 0)
        {
            var places = (await lookup.TopicsAsync(topics.ToList(), ct)).ToDictionary(t => t.Id);
            foreach (var id in topics)
            {
                if (!places.TryGetValue(id, out var place) || place.IsArchived || !grades.Contains(place.Grade) || !subjects.Contains(place.SubjectCode, StringComparer.Ordinal))
                {
                    return Result.Failure(ContentErrors.Invalid("topics", "Choose sub-strands from the chosen grades and subjects."));
                }
            }
        }

        if (objectives.Count > 0)
        {
            var places = (await lookup.ObjectivesAsync(objectives.ToList(), ct)).ToDictionary(o => o.Id);
            if (objectives.Any(id => !places.TryGetValue(id, out var place) || place.IsArchived || !topics.Contains(place.SubStrandId)))
            {
                return Result.Failure(ContentErrors.Invalid("objectives", "Choose learning outcomes of the chosen sub-strands."));
            }
        }

        return Result.Success();
    }
}
