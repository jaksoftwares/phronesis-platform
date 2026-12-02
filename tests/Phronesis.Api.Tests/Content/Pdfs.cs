using System.Net.Http.Headers;
using System.Net.Http.Json;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Phronesis.Api.Tests.Content;

/// <summary>Real PDFs for upload tests, and reading back what the API sends.</summary>
internal static class Pdfs
{
    /// <summary>A valid PDF with blank pages.</summary>
    public static byte[] Sample(int pages = 3)
    {
        using var document = new PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            document.AddPage();
        }

        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }

    public static int PageCount(byte[] pdf)
    {
        using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return document.PageCount;
    }

    /// <summary>The text drawn on the pages (content streams, decompressed), for finding the watermark.</summary>
    public static string Text(byte[] pdf)
    {
        using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var text = new System.Text.StringBuilder();
        foreach (var page in document.Pages)
        {
            for (var i = 0; i < page.Contents.Elements.Count; i++)
            {
                if (page.Contents.Elements.GetObject(i) is PdfDictionary { Stream: { } stream })
                {
                    text.Append(System.Text.Encoding.Latin1.GetString(stream.UnfilteredValue));
                }
            }
        }

        return text.ToString();
    }

    public static MultipartFormDataContent Form(byte[] content, string fileName = "notes.pdf")
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        return new MultipartFormDataContent { { file, "file", fileName } };
    }

    /// <summary>For past papers and exams, the exam details they need before review; nothing for other types.</summary>
    public static async Task ExamAsync(HttpClient client, string root, Guid id, string type, CancellationToken ct = default)
    {
        if (type is "PastPaper" or "Exam")
        {
            using var response = await client.PutAsJsonAsync($"{root}/{id}/exam", new { kind = "PastPaper", year = 2024, paperNumber = 1, durationMinutes = 150, totalMarks = 100 }, ct);
            response.EnsureSuccessStatusCode();
        }
    }

    /// <summary>Uploads a sample PDF as the resource's document under <paramref name="root"/> (/me/resources or /admin/resources).</summary>
    public static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string root, Guid id, int pages = 3, CancellationToken ct = default)
    {
        using var form = Form(Sample(pages));
        return await client.PostAsync($"{root}/{id}/file", form, ct);
    }
}
