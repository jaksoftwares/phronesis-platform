using System.Globalization;
using System.Security.Cryptography;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Academic;

/// <summary>A file to download.</summary>
public sealed record SpreadsheetFile(byte[] Content, string FileName);

public sealed record CurriculumVersionItem(
    int Number, string ApprovedBy, DateOnly ApprovedOn, string? Notes, string FileName, string ImportedBy, DateTimeOffset ImportedAt, int Added, int Changed, int Archived);

internal static class Uploads
{
    public const long MaxBytes = 5 * 1024 * 1024;

    public static readonly Error TooLarge = new ValidationError(new Dictionary<string, string[]>
    {
        ["file"] = ["The file is larger than 5 MB. Split it by grade or subject and import each part."],
    });

    /// <summary>Reads the upload once into memory (it's small) and hashes it.</summary>
    public static async Task<Result<(MemoryStream Content, string Sha256)>> BufferAsync(Stream upload, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await upload.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
            {
                return TooLarge;
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        var sha = Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
        return (buffer, sha);
    }
}

// ---------------------------------------------------------------- template and export

public sealed record GetCurriculumTemplate : IQuery<SpreadsheetFile>;

internal sealed class GetCurriculumTemplateHandler(ICurriculumSpreadsheet spreadsheet) : IQueryHandler<GetCurriculumTemplate, SpreadsheetFile>
{
    public Task<Result<SpreadsheetFile>> Handle(GetCurriculumTemplate query, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(new SpreadsheetFile(spreadsheet.Write([], "Phronesis curriculum template"), "phronesis-curriculum-template.xlsx")));
}

/// <summary>The whole curriculum as it stands (archived items left out), in the import format.</summary>
public sealed record ExportCurriculum : IQuery<SpreadsheetFile>;

internal sealed class ExportCurriculumHandler(ICurriculumReader reader, ICurriculumSpreadsheet spreadsheet, IClock clock)
    : IQueryHandler<ExportCurriculum, SpreadsheetFile>
{
    public async Task<Result<SpreadsheetFile>> Handle(ExportCurriculum query, CancellationToken cancellationToken)
    {
        var overview = await reader.OverviewAsync(cancellationToken);
        var names = overview.Subjects.ToDictionary(s => s.Code, s => s.Name, StringComparer.Ordinal);
        var rows = new List<CurriculumRow>();
        var row = 1;
        foreach (var grade in overview.Grades.Where(g => !g.IsArchived))
        {
            foreach (var offering in grade.Offerings.Where(o => !o.IsArchived))
            {
                var outline = await reader.OutlineAsync(grade.Number, offering.SubjectCode, includeArchived: false, cancellationToken);
                if (outline is null)
                {
                    continue;
                }

                var g = grade.Number.ToString(CultureInfo.InvariantCulture);
                CurriculumRow Row(string strandNo, string strand, string? subNo, string? sub, int? lessons, string? prereqs, string? outcome) =>
                    new(++row, g, offering.SubjectCode, names.GetValueOrDefault(offering.SubjectCode), strandNo, strand, subNo, sub,
                        lessons?.ToString(CultureInfo.InvariantCulture), prereqs, outcome, outline.Source);

                foreach (var strand in outline.Strands)
                {
                    if (strand.SubStrands.Count == 0)
                    {
                        rows.Add(Row(strand.Number, strand.Name, null, null, null, null, null));
                    }

                    foreach (var sub in strand.SubStrands)
                    {
                        var prereqs = sub.Prerequisites.Count == 0 ? null : string.Join("; ", sub.Prerequisites.Select(p => $"{p.Grade}:{p.Number}"));
                        if (sub.Outcomes.Count == 0)
                        {
                            rows.Add(Row(strand.Number, strand.Name, sub.Number, sub.Name, sub.Lessons, prereqs, null));
                        }

                        for (var i = 0; i < sub.Outcomes.Count; i++)
                        {
                            // Lessons and prerequisites once per sub-strand, on its first row.
                            rows.Add(Row(strand.Number, strand.Name, sub.Number, sub.Name, i == 0 ? sub.Lessons : null, i == 0 ? prereqs : null, sub.Outcomes[i].Text));
                        }
                    }
                }
            }
        }

        var today = clock.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new SpreadsheetFile(spreadsheet.Write(rows, $"Phronesis curriculum, exported {today}"), $"phronesis-curriculum-{today}.xlsx");
    }
}

// ---------------------------------------------------------------- preview and apply

public sealed record PreviewCurriculumImport(Stream Content, string FileName) : IQuery<ImportPreview>;

internal sealed class PreviewCurriculumImportHandler(ICurriculumSpreadsheet spreadsheet, CurriculumImporter importer)
    : IQueryHandler<PreviewCurriculumImport, ImportPreview>
{
    public async Task<Result<ImportPreview>> Handle(PreviewCurriculumImport query, CancellationToken cancellationToken)
    {
        var buffered = await Uploads.BufferAsync(query.Content, cancellationToken);
        if (buffered.IsFailure)
        {
            return buffered.Error;
        }

        using var content = buffered.Value.Content;
        var rows = spreadsheet.Read(content);
        if (rows.IsFailure)
        {
            return rows.Error;
        }

        var outcome = await importer.RunAsync(rows.Value, dryRun: true, cancellationToken);
        return new ImportPreview(
            query.FileName, rows.Value.Count(r => !r.IsEmpty), outcome.Problems, outcome.Changes,
            outcome.Count("Added"), outcome.Count("Changed") + outcome.Count("Restored"), outcome.Count("Archived"),
            outcome.Fingerprint(buffered.Value.Sha256));
    }
}

/// <param name="Fingerprint">From the preview: applies only if the import would still make exactly those changes.</param>
/// <param name="ApprovedBy">The person at Phronesis who approved the content (D-023).</param>
[Audited("curriculum.import")]
public sealed record ApplyCurriculumImport(
    Stream Content, string FileName, string Fingerprint, string ApprovedBy, DateOnly ApprovedOn, string? Notes) : ICommand<CurriculumVersionItem>;

internal sealed class ApplyCurriculumImportHandler(
    ICurriculumSpreadsheet spreadsheet,
    CurriculumImporter importer,
    ICurriculumRepository repository,
    ICurriculumCatalogue catalogue,
    ICurrentUser current,
    IAuditTrail audit,
    IClock clock) : ICommandHandler<ApplyCurriculumImport, CurriculumVersionItem>
{
    public async Task<Result<CurriculumVersionItem>> Handle(ApplyCurriculumImport command, CancellationToken cancellationToken)
    {
        var buffered = await Uploads.BufferAsync(command.Content, cancellationToken);
        if (buffered.IsFailure)
        {
            return buffered.Error;
        }

        using var content = buffered.Value.Content;
        var rows = spreadsheet.Read(content);
        if (rows.IsFailure)
        {
            return rows.Error;
        }

        // Check first without changing anything, so a stale preview or a problem leaves the curriculum untouched.
        var planned = await importer.RunAsync(rows.Value, dryRun: true, cancellationToken);
        if (planned.Problems.Count > 0)
        {
            return ImportErrors.HasProblems;
        }

        if (planned.Fingerprint(buffered.Value.Sha256) != command.Fingerprint)
        {
            return ImportErrors.ChangedSincePreview;
        }

        if (planned.Changes.Count == 0)
        {
            return ImportErrors.NothingToDo;
        }

        var curriculum = await repository.FindCurriculumAsync(cancellationToken);
        var number = (await repository.VersionsAsync(cancellationToken)).Select(v => v.Number).DefaultIfEmpty(0).Max() + 1;
        var now = clock.UtcNow;
        var version = CurriculumVersion.Record(
            curriculum!.Id, number, command.ApprovedBy, command.ApprovedOn, command.Notes, Path.GetFileName(command.FileName ?? "curriculum.xlsx"),
            buffered.Value.Sha256, current.RequiredUserId, now, planned.Count("Added"), planned.Count("Changed") + planned.Count("Restored"), planned.Count("Archived"));
        if (version.IsFailure)
        {
            return version.Error;
        }

        var applied = await importer.RunAsync(rows.Value, dryRun: false, cancellationToken);
        if (applied.Problems.Count > 0)
        {
            return ImportErrors.HasProblems;
        }

        repository.Add(version.Value);
        catalogue.Invalidate();
        audit.Record("curriculum.import", nameof(CurriculumVersion), number.ToString(CultureInfo.InvariantCulture), null, new
        {
            version.Value.FileName,
            version.Value.FileSha256,
            version.Value.ApprovedBy,
            version.Value.ApprovedOn,
            version.Value.Added,
            version.Value.Changed,
            version.Value.Archived,
        });

        var v = version.Value;
        return new CurriculumVersionItem(v.Number, v.ApprovedBy, v.ApprovedOn, v.Notes, v.FileName, "You", v.ImportedAt, v.Added, v.Changed, v.Archived);
    }
}

public sealed record ListCurriculumVersions : IQuery<IReadOnlyList<CurriculumVersionItem>>;

internal sealed class ListCurriculumVersionsHandler(ICurriculumRepository repository, People.ITeacherReviewDirectory directory)
    : IQueryHandler<ListCurriculumVersions, IReadOnlyList<CurriculumVersionItem>>
{
    public async Task<Result<IReadOnlyList<CurriculumVersionItem>>> Handle(ListCurriculumVersions query, CancellationToken cancellationToken)
    {
        var versions = await repository.VersionsAsync(cancellationToken);
        var names = await directory.NamesAsync(versions.Select(v => v.ImportedBy), cancellationToken);
        return versions.OrderByDescending(v => v.Number)
            .Select(v => new CurriculumVersionItem(
                v.Number, v.ApprovedBy, v.ApprovedOn, v.Notes, v.FileName, names.GetValueOrDefault(v.ImportedBy)?.Name ?? "A former member of staff",
                v.ImportedAt, v.Added, v.Changed, v.Archived))
            .ToList();
    }
}
