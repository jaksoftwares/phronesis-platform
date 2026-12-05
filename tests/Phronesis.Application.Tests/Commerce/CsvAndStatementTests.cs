using System.Text;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Tests.Commerce;

public sealed class CsvAndStatementTests
{
    [Theory]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("+254712345678", "'+254712345678")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("-500", "'-500")]
    [InlineData("Otieno, Brian", "\"Otieno, Brian\"")]
    [InlineData("plain", "plain")]
    public void Cells_are_safe_to_open_in_a_spreadsheet(string value, string written) => Csv.Cell(value).ShouldBe(written);

    [Fact]
    public void Written_files_start_with_a_byte_order_mark_and_read_back()
    {
        var bytes = Csv.Write(["Name", "Note"], [["Achieng", "Line one\nline \"two\""]]);
        bytes.Take(3).ShouldBe(Encoding.UTF8.GetPreamble());

        var rows = Csv.Read(Encoding.UTF8.GetString(bytes[3..]));
        rows.Count.ShouldBe(2);
        rows[1].ShouldBe(["Achieng", "Line one\nline \"two\""]);
    }

    private const string Statement = """
        Organization Name,Phronesis Homeschool
        Time Period,From 01-12-2026 To 05-12-2026

        Receipt No.,Completion Time,Initiation Time,Details,Transaction Status,Paid In,Withdrawn,Balance,Balance Confirmed,Reason Type,Other Party Info,Linked Transaction ID,A/C No.
        SKL4ABCD12,05-12-2026 10:15:32,05-12-2026 10:15:30,Pay Bill from 2547******78 - MARY ACHIENG,Completed,"8,000.00",,"8,000.00",true,Pay Bill Online,2547******78 - MARY ACHIENG,,PHX-10001
        SKL4ABCD13,05-12-2026 11:00:00,05-12-2026 11:00:00,Pay Bill from 2547******79,Failed,500.00,,,true,Pay Bill Online,,,PHX-10002
        SKL5REFUND,05-12-2026 12:00:00,05-12-2026 12:00:00,Business Payment to 2547******78 - MARY ACHIENG,Completed,,-8000.00,0.00,true,Business Payment,2547******78,,
        """;

    [Fact]
    public void A_portal_statement_is_read_past_its_preamble_keeping_completed_lines_in_kenyan_time()
    {
        var lines = PaybillStatement.Parse(Statement).Value;

        lines.Count.ShouldBe(2, "the failed line is left out");
        var paid = lines[0];
        (paid.Code, paid.PaidIn, paid.Withdrawn, paid.Account).ShouldBe(("SKL4ABCD12", 8000m, 0m, "PHX-10001"));
        paid.CompletedAt.ShouldBe(new DateTimeOffset(2026, 12, 5, 10, 15, 32, TimeSpan.FromHours(3)));
        paid.OtherParty.ShouldBe("2547******78 - MARY ACHIENG");
        (lines[1].Code, lines[1].Withdrawn, lines[1].Details).ShouldBe(("SKL5REFUND", 8000m, "Business Payment to 2547******78 - MARY ACHIENG"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Name,Email\nMary,mary@example.test")]
    [InlineData("Receipt No.,Details\nSKL4ABCD12,x")]
    public void Anything_else_is_refused(string text) => PaybillStatement.Parse(text).Error.ShouldBeOfType<ValidationError>();
}
