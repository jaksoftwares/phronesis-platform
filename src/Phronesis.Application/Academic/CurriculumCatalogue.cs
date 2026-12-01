namespace Phronesis.Application.Academic;

public sealed record CatalogueLevel(string Code, string Name, int SortOrder, bool IsArchived);

/// <param name="Subjects">Codes of the subjects the grade offers (offerings not archived), in display order.</param>
public sealed record CatalogueGrade(int Number, string Name, string LevelCode, int SortOrder, bool IsArchived, IReadOnlyList<string> Subjects);

/// <param name="Grades">Grade numbers that offer the subject (offerings not archived).</param>
public sealed record CatalogueSubject(string Code, string Name, int SortOrder, bool IsArchived, IReadOnlySet<int> Grades);

/// <summary>
/// The live curriculum as other modules read it: levels, grades and subjects with what each grade offers.
/// Archived items stay findable (old records still name them) but are never offered for new choices.
/// </summary>
public sealed class CurriculumSnapshot
{
    private readonly Dictionary<int, CatalogueGrade> _grades;
    private readonly Dictionary<string, CatalogueSubject> _subjects;

    public CurriculumSnapshot(IEnumerable<CatalogueLevel> levels, IEnumerable<CatalogueGrade> grades, IEnumerable<CatalogueSubject> subjects)
    {
        Levels = levels.OrderBy(l => l.SortOrder).ToList();
        Grades = grades.OrderBy(g => g.SortOrder).ThenBy(g => g.Number).ToList();
        Subjects = subjects.OrderBy(s => s.SortOrder).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();
        _grades = Grades.ToDictionary(g => g.Number);
        _subjects = Subjects.ToDictionary(s => s.Code, StringComparer.Ordinal);
    }

    public IReadOnlyList<CatalogueLevel> Levels { get; }

    public IReadOnlyList<CatalogueGrade> Grades { get; }

    public IReadOnlyList<CatalogueSubject> Subjects { get; }

    public CatalogueGrade? FindGrade(int number) => _grades.GetValueOrDefault(number);

    public CatalogueSubject? FindSubject(string code) => code is null ? null : _subjects.GetValueOrDefault(code);

    /// <summary>A grade that can be chosen now.</summary>
    public bool IsOpenGrade(int number) => FindGrade(number) is { IsArchived: false } g && Levels.Any(l => l.Code == g.LevelCode && !l.IsArchived);

    /// <summary>The subject can be chosen in that grade now: both open, and the grade offers it.</summary>
    public bool IsOffered(int grade, string subjectCode) =>
        IsOpenGrade(grade) && FindSubject(subjectCode) is { IsArchived: false } s && s.Grades.Contains(grade);

    /// <summary>Open subjects offered in an open grade, in display order.</summary>
    public IReadOnlyList<CatalogueSubject> SubjectsFor(int grade) =>
        IsOpenGrade(grade) ? Subjects.Where(s => !s.IsArchived && s.Grades.Contains(grade)).ToList() : [];
}

/// <summary>Cached reads of the curriculum. Changes to the taxonomy call <see cref="Invalidate"/>.</summary>
public interface ICurriculumCatalogue
{
    Task<CurriculumSnapshot> CurrentAsync(CancellationToken cancellationToken);

    /// <summary>Changes every time the curriculum changes; other caches key on it.</summary>
    long Version { get; }

    void Invalidate();
}
