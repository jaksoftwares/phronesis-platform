using System.IO.Compression;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Academic;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Academic;

/// <summary>
/// The curriculum spreadsheet as an Excel workbook: a "Read me" sheet explaining every column, and the
/// "Curriculum" sheet with one row per learning outcome. Columns are found by their headings, so their
/// order can change; formulas, colours and extra columns are ignored.
/// </summary>
internal sealed class ClosedXmlCurriculumSpreadsheet : ICurriculumSpreadsheet
{
    private const string ReadMe = "Read me";

    private const long MaxUnpackedBytes = 100 * 1024 * 1024;

    private const int MaxParts = 1_000;

    private static readonly ValidationError NotASpreadsheet = new(new Dictionary<string, string[]>
    {
        ["file"] = ["This isn't an Excel workbook (.xlsx). Start from the template, or save the file as .xlsx."],
    });

    public Result<IReadOnlyList<CurriculumRow>> Read(Stream content)
    {
        XLWorkbook workbook;
        try
        {
            if (UnpacksTooLarge(content))
            {
                return Problem("The workbook is too large once opened. Start from the template, or import fewer rows at a time.");
            }

            workbook = new XLWorkbook(content);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException or IOException or FormatException or NotSupportedException)
        {
            return NotASpreadsheet;
        }

        using (workbook)
        {
            if (!workbook.TryGetWorksheet(CurriculumColumns.Sheet, out var sheet))
            {
                return Problem($"The workbook has no sheet called “{CurriculumColumns.Sheet}”. Start from the template.");
            }

            var header = sheet.Row(1);
            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var cell in header.CellsUsed())
            {
                columns.TryAdd(cell.GetString().Trim(), cell.Address.ColumnNumber);
            }

            var missing = CurriculumColumns.All.Select(c => c.Header).Where(h => !columns.ContainsKey(h)).ToList();
            if (missing.Count > 0)
            {
                return Problem($"The Curriculum sheet is missing the column(s): {string.Join(", ", missing)}. Start from the template.");
            }

            var last = sheet.LastRowUsed()?.RowNumber() ?? 1;
            if (last - 1 > CurriculumColumns.MaxRows)
            {
                return Problem($"The sheet has {last - 1} rows; import up to {CurriculumColumns.MaxRows} at a time.");
            }

            string? Get(IXLRow row, string column)
            {
                var value = row.Cell(columns[column]).GetFormattedString().Trim();
                return value.Length == 0 ? null : value;
            }

            var rows = new List<CurriculumRow>(last);
            for (var n = 2; n <= last; n++)
            {
                var r = sheet.Row(n);
                rows.Add(new CurriculumRow(
                    n, Get(r, "Grade"), Get(r, "Subject code"), Get(r, "Subject"), Get(r, "Strand no."), Get(r, "Strand"),
                    Get(r, "Sub-strand no."), Get(r, "Sub-strand"), Get(r, "Lessons"), Get(r, "Prerequisites"), Get(r, "Learning outcome"), Get(r, "Source")));
            }

            return rows;
        }
    }

    /// <summary>
    /// An .xlsx is a zip file, so a small upload can unpack to gigabytes. Counts the real unpacked bytes (the sizes a zip
    /// declares can lie) and stops at the limit, before the workbook is loaded into memory.
    /// </summary>
    private static bool UnpacksTooLarge(Stream content)
    {
        using (var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.Entries.Count > MaxParts)
            {
                return true;
            }

            var left = MaxUnpackedBytes;
            var buffer = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                using var part = entry.Open();
                int read;
                while ((read = part.Read(buffer, 0, buffer.Length)) > 0)
                {
                    left -= read;
                    if (left < 0)
                    {
                        return true;
                    }
                }
            }
        }

        content.Position = 0;
        return false;
    }

    public byte[] Write(IReadOnlyList<CurriculumRow> rows, string title)
    {
        ArgumentNullException.ThrowIfNull(rows);
        using var workbook = new XLWorkbook();
        workbook.Properties.Title = title;
        workbook.Properties.Author = "Phronesis Homeschool";

        var readMe = workbook.AddWorksheet(ReadMe);
        readMe.Cell(1, 1).Value = title;
        readMe.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16);
        string[] intro =
        [
            "Put the curriculum on the “Curriculum” sheet: one row for each learning outcome. Repeat the grade, subject, strand and sub-strand on every row.",
            "Each grade and subject in the file replaces that outline: anything not in the file is archived (never deleted), anything archived that is in the file comes back.",
            "Grades and subjects not in the file are left as they are. Strands and sub-strands are matched by their numbers, learning outcomes by their wording.",
            "In the Staff Console (Curriculum → Import), preview the file first: you see every change and any problems, with the row number. Nothing changes until you apply it.",
            "Applying records a new curriculum version, with the name of the person at Phronesis who approved the content.",
        ];
        for (var i = 0; i < intro.Length; i++)
        {
            readMe.Cell(3 + i, 1).Value = intro[i];
        }

        var start = 4 + intro.Length;
        readMe.Cell(start, 1).Value = "Column";
        readMe.Cell(start, 2).Value = "What goes in it";
        readMe.Cell(start, 3).Value = "Example";
        readMe.Range(start, 1, start, 3).Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#F3E6E8"));
        string[] example =
            ["7", "mathematics", "Mathematics", "1.0", "Numbers", "1.1", "Whole Numbers", "8", "", "read and write numbers up to 1,000,000 in symbols and in words", "KICD Grade 7 Mathematics Curriculum Design"];
        for (var i = 0; i < CurriculumColumns.All.Count; i++)
        {
            readMe.Cell(start + 1 + i, 1).Value = CurriculumColumns.All[i].Header;
            readMe.Cell(start + 1 + i, 2).Value = CurriculumColumns.All[i].Help;
            readMe.Cell(start + 1 + i, 3).Value = example[i];
        }

        readMe.Column(1).Width = 20;
        readMe.Column(2).Width = 90;
        readMe.Column(3).Width = 45;
        readMe.Column(2).Style.Alignment.SetWrapText(true);

        var sheet = workbook.AddWorksheet(CurriculumColumns.Sheet);
        int[] widths = [8, 26, 28, 11, 32, 15, 36, 9, 22, 70, 45];
        for (var i = 0; i < CurriculumColumns.All.Count; i++)
        {
            var cell = sheet.Cell(1, i + 1);
            cell.Value = CurriculumColumns.All[i].Header;
            cell.CreateComment().AddText(CurriculumColumns.All[i].Help);
            sheet.Column(i + 1).Width = widths[i];
        }

        sheet.Row(1).Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(XLColor.FromHtml("#9E1B32"));
        sheet.SheetView.FreezeRows(1);
        sheet.Column(10).Style.Alignment.SetWrapText(true);

        // Numbers like 1.0 and 1.10 must stay text, or Excel would turn them into 1 and 1.1.
        foreach (var column in new[] { 4, 6 })
        {
            sheet.Column(column).Style.NumberFormat.SetFormat("@");
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            string?[] values =
                [row.Grade, row.SubjectCode, row.SubjectName, row.StrandNumber, row.StrandName, row.SubStrandNumber, row.SubStrandName, row.Lessons, row.Prerequisites, row.Outcome, row.Source];
            for (var c = 0; c < values.Length; c++)
            {
                if (values[c] is { } v)
                {
                    var cell = sheet.Cell(r + 2, c + 1);
                    if ((c == 0 || c == 7) && int.TryParse(v, out var number))
                    {
                        cell.Value = number;
                    }
                    else
                    {
                        cell.SetValue(v);
                    }
                }
            }
        }

        if (rows.Count > 0)
        {
            sheet.Range(1, 1, rows.Count + 1, CurriculumColumns.All.Count).SetAutoFilter();
        }

        sheet.SetTabActive();
        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }

    private static Result<IReadOnlyList<CurriculumRow>> Problem(string message) =>
        new ValidationError(new Dictionary<string, string[]> { ["file"] = [message] });
}

internal sealed class CurriculumVersionConfiguration : IEntityTypeConfiguration<CurriculumVersion>
{
    public void Configure(EntityTypeBuilder<CurriculumVersion> builder)
    {
        builder.ToTable("curriculum_versions", Schemas.Academic);
        builder.HasKey(v => v.Id);
        builder.HasOne<Domain.Academic.Curriculum>().WithMany().HasForeignKey(v => v.CurriculumId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(v => new { v.CurriculumId, v.Number }).IsUnique();
        builder.Property(v => v.ApprovedBy).HasMaxLength(CurriculumVersion.MaxApproverLength);
        builder.Property(v => v.Notes).HasMaxLength(CurriculumVersion.MaxNotesLength);
        builder.Property(v => v.FileName).HasMaxLength(255);
        builder.Property(v => v.FileSha256).HasMaxLength(64).IsFixedLength();
    }
}
