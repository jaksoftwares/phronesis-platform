using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Reporting;

/// <summary>Report files are private: never cached by browsers or proxies, and never opened as anything but CSV.</summary>
internal static class ReportFiles
{
    public const string CsvType = "text/csv";

    public static IResult ToCsv(this Result<CsvFile> file, HttpContext http) =>
        file.IsFailure ? file.ToProblem() : Private(http, Results.File(file.Value.Content, CsvType + "; charset=utf-8", file.Value.FileName));

    public static IResult Private(HttpContext http, IResult file)
    {
        http.Response.Headers.CacheControl = "no-store, private";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return file;
    }
}
