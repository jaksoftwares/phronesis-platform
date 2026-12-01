using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Academic;

/// <summary>One row of the curriculum spreadsheet, as written in the file (parsed and checked by the import).</summary>
/// <param name="Row">The spreadsheet row number, for messages.</param>
public sealed record CurriculumRow(
    int Row,
    string? Grade,
    string? SubjectCode,
    string? SubjectName,
    string? StrandNumber,
    string? StrandName,
    string? SubStrandNumber,
    string? SubStrandName,
    string? Lessons,
    string? Prerequisites,
    string? Outcome,
    string? Source)
{
    public bool IsEmpty =>
        new[] { Grade, SubjectCode, SubjectName, StrandNumber, StrandName, SubStrandNumber, SubStrandName, Lessons, Prerequisites, Outcome, Source }
            .All(string.IsNullOrWhiteSpace);
}

/// <summary>The spreadsheet's columns, in order, with what goes in each (also written to the template's "Read me" sheet).</summary>
public static class CurriculumColumns
{
    public static readonly IReadOnlyList<(string Header, string Help)> All =
    [
        ("Grade", "The grade number, e.g. 7. The grade must already exist."),
        ("Subject code", "The subject's code, e.g. mathematics. A new code adds a subject."),
        ("Subject", "The subject's name. Needed for a new subject; changing it renames the subject."),
        ("Strand no.", "The strand number from the curriculum design, e.g. 1.0."),
        ("Strand", "The strand's name."),
        ("Sub-strand no.", "The sub-strand number, e.g. 1.2. Leave blank for a strand with no sub-strands yet."),
        ("Sub-strand", "The sub-strand's name."),
        ("Lessons", "Suggested number of lessons for the sub-strand, from the design. Optional."),
        ("Prerequisites", "Sub-strands to cover first, same subject: grade:number, separated by semicolons, e.g. 7:1.1; 7:1.2. Optional."),
        ("Learning outcome", "One specific learning outcome per row: what the learner should be able to do. Optional."),
        ("Source", "Where the content comes from, e.g. KICD Grade 7 Mathematics Curriculum Design (2024). One per grade and subject."),
    ];

    public const string Sheet = "Curriculum";

    public const int MaxRows = 20_000;
}

/// <summary>Reads and writes the curriculum spreadsheet (.xlsx). Infrastructure.</summary>
public interface ICurriculumSpreadsheet
{
    /// <summary>The rows of the "Curriculum" sheet, or why the file can't be read.</summary>
    Result<IReadOnlyList<CurriculumRow>> Read(Stream content);

    /// <param name="rows">Data rows; none for the template.</param>
    byte[] Write(IReadOnlyList<CurriculumRow> rows, string title);
}

public sealed record ImportProblem(int Row, string Column, string Message);

/// <param name="Action">Added, Changed, Restored or Archived.</param>
/// <param name="What">The item, e.g. "Grade 7 Mathematics · sub-strand 1.2 Fractions".</param>
public sealed record ImportChange(string Action, string What, string? Detail);

/// <param name="Fingerprint">Pass back to apply: the import goes ahead only if it would still make exactly these changes.</param>
public sealed record ImportPreview(
    string FileName,
    int Rows,
    IReadOnlyList<ImportProblem> Problems,
    IReadOnlyList<ImportChange> Changes,
    int Added,
    int Changed,
    int Archived,
    string Fingerprint);

public static class ImportErrors
{
    public static readonly Error HasProblems = Error.Conflict(
        "curriculum.import_has_problems", "The file has problems. Preview it, correct them in the spreadsheet and upload it again.");

    public static readonly Error ChangedSincePreview = Error.Conflict(
        "curriculum.import_changed", "The curriculum or the file has changed since the preview. Preview it again before applying.");

    public static readonly Error NothingToDo = Error.Conflict(
        "curriculum.import_no_changes", "The file matches the curriculum already, so there is nothing to apply.");
}

/// <summary>
/// The import: rows are parsed into outlines, then synchronised with the curriculum. The same routine runs as a
/// dry run for the preview and for real on apply, so the preview shows exactly what applying will do. For every
/// grade and subject in the file, the file is the full outline: missing items are archived (never deleted),
/// archived items that reappear are restored. Grades and subjects not in the file are left alone.
/// </summary>
internal sealed class CurriculumImporter(ICurriculumRepository repository)
{
    private sealed record PrereqKey(int Grade, string Number);

    private sealed class SubModel(int row, string number, string name)
    {
        public int Row { get; } = row;

        public string Number { get; } = number;

        public string Name { get; } = name;

        public int? Lessons { get; set; }

        public List<PrereqKey> Prerequisites { get; } = [];

        public List<(int Row, string Text)> Outcomes { get; } = [];
    }

    private sealed class StrandModel(string number, string name)
    {
        public string Number { get; } = number;

        public string Name { get; } = name;

        public List<SubModel> Subs { get; } = [];
    }

    private sealed class OfferingModel(int grade, string subjectCode)
    {
        public int Grade { get; } = grade;

        public string SubjectCode { get; } = subjectCode;

        public string? SubjectName { get; set; }

        public string? Source { get; set; }

        public List<StrandModel> Strands { get; } = [];
    }

    public sealed record Outcome(IReadOnlyList<ImportProblem> Problems, IReadOnlyList<ImportChange> Changes)
    {
        public int Count(string action) => Changes.Count(c => c.Action == action);

        public string Fingerprint(string fileSha256) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                fileSha256 + "\n" + string.Join("\n", Changes.Select(c => $"{c.Action}|{c.What}|{c.Detail}")))));
    }

    public async Task<Outcome> RunAsync(IReadOnlyList<CurriculumRow> rows, bool dryRun, CancellationToken ct)
    {
        var problems = new List<ImportProblem>();
        var changes = new List<ImportChange>();
        var grades = (await repository.GradesAsync(ct)).ToDictionary(g => g.Number);
        var model = Parse(rows, grades.Keys.ToHashSet(), problems);
        if (problems.Count > 0)
        {
            return new Outcome(problems, []);
        }

        var curriculum = await repository.FindCurriculumAsync(ct);
        if (curriculum is null)
        {
            return new Outcome([new ImportProblem(0, string.Empty, "There is no curriculum to import into.")], []);
        }

        // Sub-strands by subject: (grade, number) → id, and which ones the file sets prerequisites for.
        var keysBySubject = new Dictionary<string, Dictionary<PrereqKey, Guid>>(StringComparer.Ordinal);
        var wanted = new List<(string Subject, int Grade, SubStrand Entity, SubModel Model)>();
        var newSubjects = new Dictionary<string, Subject>(StringComparer.Ordinal);

        foreach (var o in model)
        {
            var label = $"Grade {o.Grade} {o.SubjectName ?? o.SubjectCode}";
            var subject = await repository.FindSubjectAsync(o.SubjectCode, ct) ?? newSubjects.GetValueOrDefault(o.SubjectCode);
            if (subject is null)
            {
                var created = Subject.Create(curriculum.Id, o.SubjectCode, o.SubjectName!, CurriculumEditing.Next((await repository.SubjectsAsync(ct)).Select(s => s.SortOrder)) + newSubjects.Count);
                if (created.IsFailure)
                {
                    problems.Add(new ImportProblem(0, "Subject", $"{o.SubjectCode}: {created.Error.Message}"));
                    continue;
                }

                subject = created.Value;
                newSubjects[o.SubjectCode] = subject;
                changes.Add(new ImportChange("Added", $"Subject {o.SubjectName} ({o.SubjectCode})", null));
                if (!dryRun)
                {
                    repository.Add(subject);
                }
            }
            else if (!newSubjects.ContainsKey(o.SubjectCode))
            {
                if (o.SubjectName is not null && o.SubjectName != subject.Name)
                {
                    changes.Add(new ImportChange("Changed", $"Subject {subject.Code}", $"renamed from {subject.Name} to {o.SubjectName}"));
                    if (!dryRun)
                    {
                        subject.Rename(o.SubjectName);
                    }
                }

                if (subject.IsArchived)
                {
                    changes.Add(new ImportChange("Restored", $"Subject {subject.Name}", null));
                    if (!dryRun)
                    {
                        subject.Restore();
                    }
                }
            }

            if (!keysBySubject.TryGetValue(o.SubjectCode, out var keys))
            {
                keys = [];
                foreach (var (existing, grade) in await repository.SubStrandsWithGradeAsync(subject.Id, ct))
                {
                    keys[new PrereqKey(grade, existing.Number)] = existing.Id;
                }

                keysBySubject[o.SubjectCode] = keys;
            }

            var gradeEntity = grades[o.Grade];
            var offering = newSubjects.ContainsKey(o.SubjectCode) ? null : await repository.FindOfferingAsync(gradeEntity.Id, subject.Id, ct);
            var newOffering = offering is null;
            if (offering is null)
            {
                // A new offering's source is part of adding it, not a change.
                changes.Add(new ImportChange("Added", $"{label}: offered in the grade", o.Source));
                offering = GradeSubject.Offer(gradeEntity.Id, subject.Id);
                if (!dryRun)
                {
                    repository.Add(offering);
                }
            }
            else if (offering.IsArchived)
            {
                changes.Add(new ImportChange("Restored", $"{label}: offered in the grade", null));
                if (!dryRun)
                {
                    offering.Restore();
                }
            }

            if (o.Source != offering.Source && o.Source is not null)
            {
                if (!newOffering)
                {
                    changes.Add(new ImportChange("Changed", $"{label}: source", o.Source));
                }

                if (!dryRun)
                {
                    offering.SetSource(o.Source);
                }
            }

            var existingStrands = (await repository.StrandsAsync(offering.Id, ct)).ToDictionary(s => s.Number, StringComparer.Ordinal);
            for (var si = 0; si < o.Strands.Count; si++)
            {
                var sm = o.Strands[si];
                var what = $"{label} · strand {sm.Number} {sm.Name}";
                Strand strand;
                List<SubStrand> existingSubs;
                if (existingStrands.Remove(sm.Number, out var found))
                {
                    strand = found;
                    Sync(strand, sm.Name, si + 1, what, changes, dryRun);
                    existingSubs = [.. await repository.SubStrandsAsync(strand.Id, ct)];
                }
                else
                {
                    strand = Strand.Create(offering.Id, sm.Number, sm.Name, si + 1).Value;
                    changes.Add(new ImportChange("Added", what, null));
                    if (!dryRun)
                    {
                        repository.Add(strand);
                    }

                    existingSubs = [];
                }

                var subsByNumber = existingSubs.ToDictionary(s => s.Number, StringComparer.Ordinal);
                for (var bi = 0; bi < sm.Subs.Count; bi++)
                {
                    var bm = sm.Subs[bi];
                    var subWhat = $"{label} · sub-strand {bm.Number} {bm.Name}";
                    SubStrand sub;
                    List<LearningOutcome> existingOutcomes;
                    if (subsByNumber.Remove(bm.Number, out var foundSub))
                    {
                        sub = foundSub;
                        Sync(sub, bm.Name, bi + 1, subWhat, changes, dryRun);
                        if (sub.Lessons != bm.Lessons)
                        {
                            changes.Add(new ImportChange("Changed", subWhat, $"lessons {Show(sub.Lessons)} → {Show(bm.Lessons)}"));
                            if (!dryRun)
                            {
                                sub.SetLessons(bm.Lessons);
                            }
                        }

                        existingOutcomes = [.. await repository.OutcomesAsync(sub.Id, ct)];
                    }
                    else
                    {
                        sub = SubStrand.Create(strand.Id, bm.Number, bm.Name, bm.Lessons, bi + 1).Value;
                        changes.Add(new ImportChange("Added", subWhat, bm.Lessons is null ? null : $"{bm.Lessons} lessons"));
                        if (!dryRun)
                        {
                            repository.Add(sub);
                        }

                        existingOutcomes = [];
                    }

                    keys[new PrereqKey(o.Grade, bm.Number)] = sub.Id;
                    wanted.Add((o.SubjectCode, o.Grade, sub, bm));

                    var outcomesByText = existingOutcomes.GroupBy(x => x.Text, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                    for (var oi = 0; oi < bm.Outcomes.Count; oi++)
                    {
                        var text = bm.Outcomes[oi].Text;
                        var outcomeWhat = $"{label} · {bm.Number} outcome “{Shorten(text)}”";
                        if (outcomesByText.Remove(text, out var outcome))
                        {
                            if (outcome.IsArchived)
                            {
                                changes.Add(new ImportChange("Restored", outcomeWhat, null));
                                if (!dryRun)
                                {
                                    outcome.Restore();
                                }
                            }

                            if (outcome.SortOrder != oi + 1 && !dryRun)
                            {
                                outcome.MoveTo(oi + 1);
                            }
                        }
                        else
                        {
                            changes.Add(new ImportChange("Added", outcomeWhat, null));
                            if (!dryRun)
                            {
                                repository.Add(LearningOutcome.Create(sub.Id, text, oi + 1).Value);
                            }
                        }
                    }

                    foreach (var left in outcomesByText.Values.Where(x => !x.IsArchived))
                    {
                        changes.Add(new ImportChange("Archived", $"{label} · {bm.Number} outcome “{Shorten(left.Text)}”", "not in the file"));
                        if (!dryRun)
                        {
                            left.Archive();
                        }
                    }
                }

                foreach (var left in subsByNumber.Values.Where(x => !x.IsArchived))
                {
                    changes.Add(new ImportChange("Archived", $"{label} · sub-strand {left.Number} {left.Name}", "not in the file"));
                    if (!dryRun)
                    {
                        left.Archive();
                    }
                }
            }

            foreach (var left in existingStrands.Values.Where(x => !x.IsArchived))
            {
                changes.Add(new ImportChange("Archived", $"{label} · strand {left.Number} {left.Name}", "not in the file"));
                if (!dryRun)
                {
                    left.Archive();
                }
            }
        }

        // Prerequisites last, once every sub-strand in the file has an ID.
        foreach (var (subjectCode, grade, entity, m) in wanted)
        {
            var keys = keysBySubject[subjectCode];
            var resolved = new List<Guid>();
            foreach (var key in m.Prerequisites)
            {
                if (keys.TryGetValue(key, out var prereq) && prereq != entity.Id)
                {
                    resolved.Add(prereq);
                }
                else
                {
                    problems.Add(new ImportProblem(m.Row, "Prerequisites", $"No sub-strand {key.Number} in Grade {key.Grade} {subjectCode} (or it is the sub-strand itself)."));
                }
            }

            var current = entity.Prerequisites;
            if (!current.ToHashSet().SetEquals(resolved))
            {
                var keyOf = keys.ToDictionary(k => k.Value, k => $"{k.Key.Grade}:{k.Key.Number}");
                changes.Add(new ImportChange(
                    "Changed",
                    $"Grade {grade} {subjectCode} · sub-strand {m.Number} prerequisites",
                    resolved.Count == 0 ? "none" : string.Join("; ", resolved.Select(r => keyOf.GetValueOrDefault(r, "?")))));
                if (!dryRun)
                {
                    entity.SetPrerequisites(resolved);
                }
            }
        }

        return new Outcome(problems, changes);
    }

    private static void Sync(CurriculumItem item, string name, int position, string what, List<ImportChange> changes, bool dryRun)
    {
        if (item.Name != name)
        {
            changes.Add(new ImportChange("Changed", what, $"renamed from {item.Name}"));
            if (!dryRun)
            {
                item.Rename(name);
            }
        }

        if (item.IsArchived)
        {
            changes.Add(new ImportChange("Restored", what, null));
            if (!dryRun)
            {
                item.Restore();
            }
        }

        // A new position is applied without being reported: the outline's order simply follows the file.
        if (item.SortOrder != position && !dryRun)
        {
            item.MoveTo(position);
        }
    }

    private static string Show(int? lessons) => lessons?.ToString(CultureInfo.InvariantCulture) ?? "none";

    private static string Shorten(string text) => text.Length <= 60 ? text : text[..57] + "...";

    private static List<OfferingModel> Parse(IReadOnlyList<CurriculumRow> rows, HashSet<int> grades, List<ImportProblem> problems)
    {
        var offerings = new List<OfferingModel>();
        var byKey = new Dictionary<(int, string), OfferingModel>();
        var subjectNames = new Dictionary<string, (string Name, int Row)>(StringComparer.Ordinal);
        var data = rows.Where(r => !r.IsEmpty).ToList();
        if (data.Count == 0)
        {
            problems.Add(new ImportProblem(0, string.Empty, "The Curriculum sheet has no rows."));
        }

        if (data.Count > CurriculumColumns.MaxRows)
        {
            problems.Add(new ImportProblem(0, string.Empty, $"The file has {data.Count} rows; import up to {CurriculumColumns.MaxRows} at a time."));
            return offerings;
        }

        foreach (var r in data)
        {
            void Problem(string column, string message) => problems.Add(new ImportProblem(r.Row, column, message));

            if (!int.TryParse(r.Grade?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var grade) || !grades.Contains(grade))
            {
                Problem("Grade", $"“{r.Grade}” isn't a grade in the curriculum.");
                continue;
            }

            var code = r.SubjectCode?.Trim() ?? string.Empty;
            if (!CurriculumRules.IsValidCode(code))
            {
                Problem("Subject code", "Use the subject's code: lower-case letters, digits and underscores, e.g. integrated_science.");
                continue;
            }

            var subjectName = string.IsNullOrWhiteSpace(r.SubjectName) ? null : r.SubjectName.Trim();
            if (subjectName is not null)
            {
                if (subjectName.Length > CurriculumRules.MaxNameLength)
                {
                    Problem("Subject", $"Keep the name to {CurriculumRules.MaxNameLength} characters.");
                }
                else if (subjectNames.TryGetValue(code, out var seen) && seen.Name != subjectName)
                {
                    Problem("Subject", $"Row {seen.Row} names {code} “{seen.Name}”; use the same name on every row.");
                }
                else
                {
                    subjectNames[code] = (subjectName, r.Row);
                }
            }

            if (!byKey.TryGetValue((grade, code), out var offering))
            {
                offering = new OfferingModel(grade, code);
                byKey[(grade, code)] = offering;
                offerings.Add(offering);
            }

            offering.SubjectName ??= subjectName;
            var source = string.IsNullOrWhiteSpace(r.Source) ? null : r.Source.Trim();
            if (source is not null)
            {
                if (source.Length > GradeSubject.MaxSourceLength)
                {
                    Problem("Source", $"Keep the source to {GradeSubject.MaxSourceLength} characters.");
                }
                else if (offering.Source is not null && offering.Source != source)
                {
                    Problem("Source", $"Grade {grade} {code} already has the source “{offering.Source}”; use one source per grade and subject.");
                }
                else
                {
                    offering.Source = source;
                }
            }

            var strandNumber = CurriculumRules.Number(r.StrandNumber, "Strand no.");
            var strandName = CurriculumRules.Name(r.StrandName, "Strand");
            if (strandNumber.IsFailure || strandName.IsFailure)
            {
                Problem(strandNumber.IsFailure ? "Strand no." : "Strand", strandNumber.IsFailure ? "Give the strand number, e.g. 1.0." : $"Give the strand's name, up to {CurriculumRules.MaxNameLength} characters.");
                continue;
            }

            var strand = offering.Strands.Find(s => s.Number == strandNumber.Value);
            if (strand is null)
            {
                strand = new StrandModel(strandNumber.Value, strandName.Value);
                offering.Strands.Add(strand);
            }
            else if (strand.Name != strandName.Value)
            {
                Problem("Strand", $"Strand {strand.Number} is called “{strand.Name}” on an earlier row; use the same name.");
                continue;
            }

            var hasSub = !string.IsNullOrWhiteSpace(r.SubStrandNumber) || !string.IsNullOrWhiteSpace(r.SubStrandName);
            if (!hasSub)
            {
                if (!string.IsNullOrWhiteSpace(r.Outcome) || !string.IsNullOrWhiteSpace(r.Lessons) || !string.IsNullOrWhiteSpace(r.Prerequisites))
                {
                    Problem("Sub-strand no.", "Lessons, prerequisites and learning outcomes belong to a sub-strand: give its number and name.");
                }

                continue;
            }

            var subNumber = CurriculumRules.Number(r.SubStrandNumber, "Sub-strand no.");
            var subName = CurriculumRules.Name(r.SubStrandName, "Sub-strand");
            if (subNumber.IsFailure || subName.IsFailure)
            {
                Problem(subNumber.IsFailure ? "Sub-strand no." : "Sub-strand", subNumber.IsFailure ? "Give the sub-strand number, e.g. 1.2." : $"Give the sub-strand's name, up to {CurriculumRules.MaxNameLength} characters.");
                continue;
            }

            var sub = strand.Subs.Find(s => s.Number == subNumber.Value);
            if (sub is null)
            {
                if (offering.Strands.Exists(s => s != strand && s.Subs.Exists(x => x.Number == subNumber.Value)))
                {
                    Problem("Sub-strand no.", $"Sub-strand {subNumber.Value} is already in another strand of Grade {grade} {code}.");
                    continue;
                }

                sub = new SubModel(r.Row, subNumber.Value, subName.Value);
                strand.Subs.Add(sub);
            }
            else if (sub.Name != subName.Value)
            {
                Problem("Sub-strand", $"Sub-strand {sub.Number} is called “{sub.Name}” on an earlier row; use the same name.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(r.Lessons))
            {
                if (!int.TryParse(r.Lessons.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lessons) || lessons < 0 || lessons > SubStrand.MaxLessons)
                {
                    Problem("Lessons", $"Give a whole number of lessons from 0 to {SubStrand.MaxLessons}.");
                }
                else if (sub.Lessons is not null && sub.Lessons != lessons)
                {
                    Problem("Lessons", $"Sub-strand {sub.Number} has {sub.Lessons} lessons on an earlier row; give the same number, or leave it blank.");
                }
                else
                {
                    sub.Lessons = lessons;
                }
            }

            if (!string.IsNullOrWhiteSpace(r.Prerequisites))
            {
                foreach (var part in r.Prerequisites.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var bits = part.Split(':', 2, StringSplitOptions.TrimEntries);
                    var (g, n) = bits.Length == 2 ? (bits[0], bits[1]) : (grade.ToString(CultureInfo.InvariantCulture), bits[0]);
                    if (!int.TryParse(g, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pg) || CurriculumRules.Number(n).IsFailure)
                    {
                        Problem("Prerequisites", $"“{part}”: write grade:number, e.g. 7:1.2.");
                        continue;
                    }

                    var key = new PrereqKey(pg, n);
                    if (!sub.Prerequisites.Contains(key))
                    {
                        sub.Prerequisites.Add(key);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(r.Outcome))
            {
                var text = r.Outcome.Trim();
                if (text.Length > LearningOutcome.MaxTextLength)
                {
                    Problem("Learning outcome", $"Keep each learning outcome to {LearningOutcome.MaxTextLength} characters.");
                }
                else if (sub.Outcomes.Exists(o => o.Text == text))
                {
                    Problem("Learning outcome", $"This learning outcome is already listed for sub-strand {sub.Number}.");
                }
                else
                {
                    sub.Outcomes.Add((r.Row, text));
                }
            }
        }

        foreach (var o in offerings.Where(o => o.SubjectName is null))
        {
            o.SubjectName = subjectNames.GetValueOrDefault(o.SubjectCode).Name;
        }

        return offerings;
    }
}
