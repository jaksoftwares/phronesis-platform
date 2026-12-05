using System.Globalization;
using System.Text;
using PdfSharp;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Phronesis.Application.Content;
using Phronesis.Domain.Common;

namespace Phronesis.Infrastructure.Content;

/// <summary>
/// PDF work with PDFsharp (MIT). Watermarks are written directly into each page's content with the standard
/// Helvetica font every PDF reader has built in, so nothing depends on fonts installed on the server: a line
/// along the top and bottom of every page, and a faint diagonal mark across it.
/// </summary>
internal sealed class PdfSharpDocuments : IPdfDocuments
{
    private const string FontName = "/PhxMark";
    private const string StateName = "/PhxFaint";

    public Result<int> CountPages(Stream pdf)
    {
        try
        {
            using var document = PdfReader.Open(pdf, PdfDocumentOpenMode.Import);
            return document.PageCount > 0 ? document.PageCount : Result.Failure<int>(ResourceFileErrors.Unreadable);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Uploads are untrusted: any failure to parse means the file can't be used, never a server error.
            return Result.Failure<int>(ResourceFileErrors.Unreadable);
        }
    }

    public byte[] Watermark(Stream pdf, int? pages, string watermark)
    {
        using var source = PdfReader.Open(pdf, PdfDocumentOpenMode.Import);
        using var output = new PdfDocument();
        output.Info.Title = source.Info.Title;
        var count = pages is { } limit ? Math.Min(limit, source.PageCount) : source.PageCount;
        var text = Escape(ToWinAnsi(watermark));

        var font = new PdfDictionary(output);
        font.Elements["/Type"] = new PdfName("/Font");
        font.Elements["/Subtype"] = new PdfName("/Type1");
        font.Elements["/BaseFont"] = new PdfName("/Helvetica");
        font.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
        output.Internals.AddObject(font);

        var faint = new PdfDictionary(output);
        faint.Elements["/Type"] = new PdfName("/ExtGState");
        faint.Elements["/ca"] = new PdfReal(0.12);
        faint.Elements["/CA"] = new PdfReal(0.12);
        output.Internals.AddObject(faint);

        for (var i = 0; i < count; i++)
        {
            var page = output.AddPage(source.Pages[i]);
            var resources = page.Elements.GetDictionary("/Resources") ?? NewDictionary(page.Elements, "/Resources");
            var fonts = resources.Elements.GetDictionary("/Font") ?? NewDictionary(resources.Elements, "/Font");
            fonts.Elements[FontName] = font.Reference;
            var states = resources.Elements.GetDictionary("/ExtGState") ?? NewDictionary(resources.Elements, "/ExtGState");
            states.Elements[StateName] = faint.Reference;

            var width = page.Width.Point;
            var height = page.Height.Point;
            var content = page.Contents.AppendContent();
            content.CreateStream(Encoding.ASCII.GetBytes(Marks(text, width, height)));
        }

        using var result = new MemoryStream();
        output.Save(result, false);
        return result.ToArray();
    }

    private static PdfDictionary NewDictionary(PdfDictionary.DictionaryElements parent, string key)
    {
        var created = new PdfDictionary();
        parent[key] = created;
        return created;
    }

    /// <summary>Page content: small grey lines top and bottom, then a large faint diagonal mark.</summary>
    private static string Marks(string text, double width, double height)
    {
        static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        var diagonal = Math.Sqrt((width * width) + (height * height));
        var size = Math.Clamp(diagonal / Math.Max(text.Length, 1) * 1.6, 10, 36);
        const double cos = 0.7071, sin = 0.7071;
        return new StringBuilder()
            .Append("q 0.45 0.45 0.45 rg BT ").Append(FontName).Append(" 7 Tf 1 0 0 1 24 ").Append(N(height - 16)).Append(" Tm (").Append(text).Append(") Tj ET Q\n")
            .Append("q 0.45 0.45 0.45 rg BT ").Append(FontName).Append(" 7 Tf 1 0 0 1 24 10 Tm (").Append(text).Append(") Tj ET Q\n")
            .Append("q ").Append(StateName).Append(" gs 0.2 0.2 0.2 rg BT ").Append(FontName).Append(' ').Append(N(size)).Append(" Tf ")
            .Append(N(cos)).Append(' ').Append(N(sin)).Append(' ').Append(N(-sin)).Append(' ').Append(N(cos)).Append(' ')
            .Append(N(width * 0.12)).Append(' ').Append(N(height * 0.18)).Append(" Tm (").Append(text).Append(") Tj ET Q\n")
            .ToString();
    }

    /// <summary>Letters the standard font can show: accents are dropped (é → e) and anything else becomes "?".</summary>
    internal static string ToWinAnsi(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var kept = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            kept.Append(c is >= ' ' and <= '~' ? c : '?');
        }

        return kept.ToString();
    }

    internal static string Escape(string text) => text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
}
