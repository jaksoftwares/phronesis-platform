
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Academic;
using Phronesis.Application.Authorization;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Academic;

/// <summary>The curriculum spreadsheet (P4.2): template, export, and import by preview then apply, recorded as versions.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class CurriculumImportTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Admin = "/api/v1/admin/curriculum";
    private const string Source = "KICD Grade 7 Test Curriculum Design (2024)";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private ICurriculumSpreadsheet Spreadsheet => factory.Services.GetRequiredService<ICurriculumSpreadsheet>();

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static string NewCode() => $"imp_{Guid.NewGuid():N}"[..20];

    private static CurriculumRow Row(
        string subject, string strandNo, string strand, string? subNo = null, string? sub = null, string? lessons = null, string? prereqs = null,
        string? outcome = null, string grade = "7") =>
        new(0, grade, subject, "Imported Science", strandNo, strand, subNo, sub, lessons, prereqs, outcome, Source);

    private byte[] File(params CurriculumRow[] rows) => Spreadsheet.Write(rows, "test");

    private static async Task<HttpResponseMessage> Preview(HttpClient client, byte[] file)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(file), "file", "curriculum.xlsx" } };
        return await client.PostAsync($"{Admin}/import/preview", form, Ct);
    }

    private static async Task<HttpResponseMessage> Apply(HttpClient client, byte[] file, string fingerprint, string approvedBy = "Dr. Achieng Odera, Head of Academics")
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(file), "file", "curriculum.xlsx" },
            { new StringContent(fingerprint), "fingerprint" },
            { new StringContent(approvedBy), "approvedBy" },
            { new StringContent("2026-11-30"), "approvedOn" },
            { new StringContent("Initial load for testing."), "notes" },
        };
        return await client.PostAsync($"{Admin}/import/apply", form, Ct);
    }

    private static async Task<JsonElement> Outline(HttpClient client, string subject, int grade = 7) =>
        await Body(await client.GetAsync($"{Admin}/grades/{grade}/subjects/{subject}", Ct));

    [Fact]
    public async Task The_template_explains_every_column_and_has_no_rows()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var response = await manager.GetAsync($"{Admin}/spreadsheet/template", Ct);

        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        response.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("phronesis-curriculum-template.xlsx");
        var rows = Spreadsheet.Read(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct)));
        rows.IsSuccess.ShouldBeTrue();
        rows.Value.ShouldAllBe(r => r.IsEmpty);
    }

    [Fact]
    public async Task The_web_app_can_read_the_downloaded_file_name()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Admin}/spreadsheet/template");
        request.Headers.Add("Origin", ApiFactory.WebOrigin);
        var response = await manager.SendAsync(request, Ct);

        response.Headers.GetValues("Access-Control-Expose-Headers").Single().ShouldContain("Content-Disposition");
    }

    [Fact]
    public async Task A_new_outline_is_previewed_without_changes_then_applied_as_a_version()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var code = NewCode();
        var file = File(
            Row(code, "1.0", "Living Things", "1.1", "Cells", "6", null, "describe the parts of a cell"),
            Row(code, "1.0", "Living Things", "1.1", "Cells", null, null, "draw and label a plant cell"),
            Row(code, "1.0", "Living Things", "1.2", "Classification", "4", "7:1.1", "group living things by their features"),
            Row(code, "2.0", "Energy"));

        var preview = await Body(await Preview(manager, file));
        preview.GetProperty("problems").GetArrayLength().ShouldBe(0);
        preview.GetProperty("rows").GetInt32().ShouldBe(4);
        var changes = preview.GetProperty("changes").EnumerateArray().Select(c => $"{c.GetProperty("action").GetString()} {c.GetProperty("what").GetString()}").ToList();
        changes.ShouldContain(c => c.StartsWith("Added Subject Imported Science", StringComparison.Ordinal));
        changes.ShouldContain(c => c.Contains("strand 2.0 Energy", StringComparison.Ordinal));
        changes.ShouldContain(c => c.Contains("prerequisites", StringComparison.Ordinal));
        var offered = preview.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("what").GetString()!.EndsWith("offered in the grade", StringComparison.Ordinal));
        offered.GetProperty("detail").GetString().ShouldBe(Source, "a new offering's source is shown with it");
        changes.ShouldNotContain(c => c.EndsWith(": source", StringComparison.Ordinal), "setting a new offering's source is not a change");
        (await manager.GetAsync($"{Admin}/grades/7/subjects/{code}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "a preview changes nothing");

        (await Code(await Apply(manager, file, "stale"))).ShouldBe("curriculum.import_changed");
        (await Code(await Apply(manager, file, preview.GetProperty("fingerprint").GetString()!, approvedBy: " "))).ShouldBe("common.validation_failed");
        var version = await Body(await Apply(manager, file, preview.GetProperty("fingerprint").GetString()!));
        version.GetProperty("approvedBy").GetString().ShouldBe("Dr. Achieng Odera, Head of Academics");
        version.GetProperty("added").GetInt32().ShouldBe(preview.GetProperty("added").GetInt32());

        var outline = await Outline(manager, code);
        outline.GetProperty("source").GetString().ShouldBe(Source);
        var strands = outline.GetProperty("strands").EnumerateArray().ToList();
        strands.Select(s => s.GetProperty("number").GetString()).ShouldBe(["1.0", "2.0"]);
        var cells = strands[0].GetProperty("subStrands")[0];
        cells.GetProperty("lessons").GetInt32().ShouldBe(6);
        cells.GetProperty("outcomes").EnumerateArray().Select(o => o.GetProperty("text").GetString()).ShouldBe(["describe the parts of a cell", "draw and label a plant cell"]);
        strands[0].GetProperty("subStrands")[1].GetProperty("prerequisites")[0].GetProperty("number").GetString().ShouldBe("1.1");

        var versions = await manager.GetFromJsonAsync<JsonElement[]>($"{Admin}/versions", Ct);
        versions![0].GetProperty("number").GetInt32().ShouldBe(version.GetProperty("number").GetInt32());
        (await Code(await Apply(manager, file, (await Body(await Preview(manager, file))).GetProperty("fingerprint").GetString()!))).ShouldBe("curriculum.import_no_changes");
    }

    [Fact]
    public async Task Reimporting_an_edited_file_renames_archives_restores_and_reorders_and_export_round_trips()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var code = NewCode();
        var first = File(
            Row(code, "1.0", "Living Things", "1.1", "Cells", "6", null, "describe the parts of a cell"),
            Row(code, "1.0", "Living Things", "1.2", "Classification", null, null, "group living things"),
            Row(code, "2.0", "Energy", "2.1", "Forms of energy", null, null, "name forms of energy"));
        await Apply(manager, first, (await Body(await Preview(manager, first))).GetProperty("fingerprint").GetString()!);

        // Energy moves first, Living Things is renamed, Classification is dropped, an outcome is reworded.
        var second = File(
            Row(code, "2.0", "Energy", "2.1", "Forms of energy", "3", null, "name forms of energy"),
            Row(code, "1.0", "Living Organisms", "1.1", "Cells", "6", null, "describe the main parts of a cell"));
        var preview = await Body(await Preview(manager, second));
        var actions = preview.GetProperty("changes").EnumerateArray().Select(c => $"{c.GetProperty("action").GetString()}: {c.GetProperty("what").GetString()} {c.GetProperty("detail")}").ToList();
        actions.ShouldContain(a => a.StartsWith("Changed", StringComparison.Ordinal) && a.Contains("Living Organisms", StringComparison.Ordinal));
        actions.ShouldContain(a => a.StartsWith("Archived", StringComparison.Ordinal) && a.Contains("1.2 Classification", StringComparison.Ordinal));
        actions.ShouldContain(a => a.StartsWith("Archived", StringComparison.Ordinal) && a.Contains("describe the parts", StringComparison.Ordinal));
        actions.ShouldContain(a => a.StartsWith("Changed", StringComparison.Ordinal) && a.Contains("lessons none", StringComparison.Ordinal));
        (await Apply(manager, second, preview.GetProperty("fingerprint").GetString()!)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var outline = await Outline(manager, code);
        outline.GetProperty("strands")[0].GetProperty("number").GetString().ShouldBe("2.0");
        outline.GetProperty("strands")[1].GetProperty("name").GetString().ShouldBe("Living Organisms");
        outline.GetProperty("strands")[1].GetProperty("subStrands").EnumerateArray()
            .Single(s => s.GetProperty("number").GetString() == "1.2").GetProperty("isArchived").GetBoolean().ShouldBeTrue("kept, archived");

        // The first file again: the archived sub-strand and outcome come back.
        var again = await Body(await Preview(manager, first));
        again.GetProperty("changes").EnumerateArray().ShouldContain(c => c.GetProperty("action").GetString() == "Restored");

        var export = await manager.GetAsync($"{Admin}/spreadsheet/export", Ct);
        var rows = Spreadsheet.Read(new MemoryStream(await export.Content.ReadAsByteArrayAsync(Ct))).Value.Where(r => r.SubjectCode == code).ToList();
        rows.Select(r => $"{r.StrandNumber}|{r.StrandName}|{r.SubStrandNumber}|{r.Lessons}|{r.Outcome}|{r.Source}").ShouldBe([
            $"2.0|Energy|2.1|3|name forms of energy|{Source}",
            $"1.0|Living Organisms|1.1|6|describe the main parts of a cell|{Source}",
        ]);
        (await Body(await Preview(manager, Spreadsheet.Write(rows, "round trip")))).GetProperty("changes").GetArrayLength()
            .ShouldBe(0, "the export imports back without changes");
    }

    [Fact]
    public async Task Problems_are_listed_with_their_row_and_nothing_is_applied()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var code = NewCode();
        var file = File(
            Row(code, "1.0", "Living Things", "1.1", "Cells", "6", null, "describe a cell"),
            Row(code, "1.0", "Living Beings", "1.2", "Classification"),
            Row(code, "2.0", "Energy", null, null, null, null, "an outcome without a sub-strand"),
            Row(code, "3.0", "Matter", "3.1", "States", "lots"),
            Row(code, "4.0", "Forces", "4.1", "Push and pull", null, "7:9.9"),
            Row(code, "5.0", "Space", grade: "15"));

        var preview = await Body(await Preview(manager, file));
        var problems = preview.GetProperty("problems").EnumerateArray()
            .Select(p => $"{p.GetProperty("row").GetInt32()}:{p.GetProperty("column").GetString()}").ToList();
        problems.ShouldContain("3:Strand");
        problems.ShouldContain("4:Sub-strand no.");
        problems.ShouldContain("5:Lessons");
        problems.ShouldContain("7:Grade");
        (await Code(await Apply(manager, file, preview.GetProperty("fingerprint").GetString()!))).ShouldBe("curriculum.import_has_problems");

        // Once the other rows are fixed, the unknown prerequisite is reported too.
        var onlyPrereq = File(Row(code, "4.0", "Forces", "4.1", "Push and pull", null, "7:9.9"));
        (await Body(await Preview(manager, onlyPrereq))).GetProperty("problems")[0].GetProperty("column").GetString().ShouldBe("Prerequisites");
        (await manager.GetAsync($"{Admin}/grades/7/subjects/{code}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_small_file_that_unpacks_to_a_huge_one_is_refused()
    {
        using var packed = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(packed, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var part = zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < 110; i++)
            {
                await part.WriteAsync(zeros, Ct);
            }
        }

        packed.Length.ShouldBeLessThan(1024 * 1024);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var refused = await Preview(manager, packed.ToArray());

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).ShouldContain("too large once opened");
    }

    [Fact]
    public async Task A_file_that_is_not_a_spreadsheet_is_refused()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var problem = await Body(await Preview(manager, "Grade,Subject\n7,maths"u8.ToArray()));
        problem.GetProperty("errors").GetProperty("file")[0].GetString()!.ShouldContain(".xlsx");

    }
}
