using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.People;

/// <summary>An applicant fills in steps 1 and 2 of the application to teach (P3.4, P3.5, P3.F2).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class TeacherApplicationTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Path = "/api/v1/me/teacher-application";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await SetReleased(true);
    }

    public async ValueTask DisposeAsync() => await SetReleased(false);

    private async Task SetReleased(bool enabled)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = 'teacher-applications'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static object Details(string born = "1990-05-02", string phone = "0712 345 678", string? tsc = "123456") => new
    {
        dateOfBirth = born,
        countyCode = 47,
        phoneNumber = phone,
        bio = "I have taught Mathematics and Integrated Science in Nairobi secondary schools for eight years.",
        yearsOfExperience = 8,
        tscNumber = tsc,
        qualifications = new[] { new { title = "BEd (Science)", institution = "Kenyatta University", yearCompleted = 2015 } },
    };

    private static object Competences(params (int Grade, string Subject)[] pairs) =>
        new { competences = pairs.Select(p => new { grade = p.Grade, subjectCode = p.Subject }).ToArray() };

    [Fact]
    public async Task An_applicant_fills_in_their_details_then_what_they_can_teach()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);

        var before = await teacher.GetFromJsonAsync<JsonElement>(Path, Ct);
        before.GetProperty("started").GetBoolean().ShouldBeFalse();
        before.GetProperty("isEditable").GetBoolean().ShouldBeTrue();

        var saved = await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        var afterDetails = await Body(saved);
        afterDetails.GetProperty("started").GetBoolean().ShouldBeTrue();
        afterDetails.GetProperty("status").GetString().ShouldBe("Draft");
        afterDetails.GetProperty("teacherStatus").GetString().ShouldBe("Applicant");
        afterDetails.GetProperty("details").GetProperty("phoneNumber").GetString().ShouldBe("+254712345678");
        afterDetails.GetProperty("history").EnumerateArray().ShouldHaveSingleItem().GetProperty("byYou").GetBoolean().ShouldBeTrue();

        (await teacher.PutAsJsonAsync($"{Path}/competences", Competences((8, "mathematics"), (7, "integrated_science"), (8, "mathematics")), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        var now = await teacher.GetFromJsonAsync<JsonElement>(Path, Ct);
        now.GetProperty("competences").EnumerateArray().Select(c => $"{c.GetProperty("grade").GetInt32()}:{c.GetProperty("subjectCode").GetString()}")
            .ShouldBe(["7:integrated_science", "8:mathematics"]);
        now.GetProperty("details").GetProperty("qualifications")[0].GetProperty("institution").GetString().ShouldBe("Kenyatta University");
        now.GetProperty("details").GetProperty("countyCode").GetInt32().ShouldBe(47);
    }

    [Fact]
    public async Task Details_are_checked()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);

        var minor = await Body(await teacher.PutAsJsonAsync($"{Path}/details", Details(born: DateTime.UtcNow.AddYears(-16).ToString("yyyy-MM-dd"), phone: "123", tsc: "AB12"), Ct));
        minor.GetProperty("code").GetString().ShouldBe("common.validation_failed");
        minor.GetProperty("errors").EnumerateObject().Select(e => e.Name).ShouldBe(["dateOfBirth", "phoneNumber", "tscNumber"], ignoreOrder: true);

        var empty = await Body(await teacher.PutAsJsonAsync($"{Path}/details", new
        {
            dateOfBirth = "1990-05-02", countyCode = 99, phoneNumber = "0712345678", bio = "Short.", yearsOfExperience = 70, tscNumber = (string?)null,
            qualifications = new[] { new { title = " ", institution = "", yearCompleted = 2015 } },
        }, Ct));
        empty.GetProperty("errors").EnumerateObject().Select(e => e.Name)
            .ShouldBe(["countyCode", "bio", "yearsOfExperience", "qualifications[0].title", "qualifications[0].institution"], ignoreOrder: true);

        (await teacher.GetFromJsonAsync<JsonElement>(Path, Ct)).GetProperty("started").GetBoolean().ShouldBeFalse("nothing is kept from a refused save");
    }

    [Fact]
    public async Task A_details_request_without_a_qualifications_list_is_refused_not_an_error()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);
        var response = await teacher.PutAsJsonAsync($"{Path}/details", new { dateOfBirth = "1990-05-02", countyCode = 47, phoneNumber = "0712345678", bio = new string('x', 60) }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Body(response)).GetProperty("errors").GetProperty("qualifications")[0].GetString().ShouldBe("Add at least one qualification.");
    }

    [Fact]
    public async Task Competences_come_after_the_details_and_must_be_offered_in_the_grade()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);

        (await Code(await teacher.PutAsJsonAsync($"{Path}/competences", Competences((8, "mathematics")), Ct))).ShouldBe("people.teacher_details_first");

        await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);
        (await Code(await teacher.PutAsJsonAsync($"{Path}/competences", Competences((7, "chemistry")), Ct))).ShouldBe("common.validation_failed", "Chemistry is a Senior School subject");
        (await Code(await teacher.PutAsJsonAsync($"{Path}/competences", Competences(), Ct))).ShouldBe("common.validation_failed");
    }

    [Fact]
    public async Task Nothing_can_be_changed_while_the_application_is_with_the_reviewers()
    {
        var (teacher, user) = await factory.SignInAsAsync(Roles.Teacher);
        await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            var application = await db.Set<TeacherApplication>().SingleAsync(a => a.TeacherUserId == user.Id, Ct);
            application.Submit(DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
            await db.SaveChangesAsync(Ct);
        }

        var refused = await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Code(refused)).ShouldBe("people.application_not_editable");

        var shown = await teacher.GetFromJsonAsync<JsonElement>(Path, Ct);
        shown.GetProperty("status").GetString().ShouldBe("Submitted");
        shown.GetProperty("isEditable").GetBoolean().ShouldBeFalse();
        shown.GetProperty("history").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task The_application_is_hidden_until_teacher_applications_are_released()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);
        await SetReleased(false);
        try
        {
            (await teacher.GetAsync(Path, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            await SetReleased(true);
        }
    }

    // ---- documents and submission (slice 3.4) ----

    private static readonly byte[] Pdf = [.. "%PDF-1.7\n"u8.ToArray(), .. new byte[200]];

    private static async Task<HttpResponseMessage> Upload(HttpClient client, string type, byte[] bytes, string name = "document.pdf")
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(type), "type");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new("application/pdf");
        form.Add(file, "file", name);
        return await client.PostAsync($"{Path}/documents", form, Ct);
    }

    private async Task<(HttpClient Client, Domain.Identity.User User)> ReadyToUpload(string? tsc = null)
    {
        var (teacher, user) = await factory.SignInAsAsync(Roles.Teacher);
        (await teacher.PutAsJsonAsync($"{Path}/details", Details(tsc: tsc), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await teacher.PutAsJsonAsync($"{Path}/competences", Competences((8, "mathematics")), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (teacher, user);
    }

    private static Task<HttpResponseMessage> Submit(HttpClient client, bool declaration = true) =>
        client.PostAsJsonAsync($"{Path}/submit", new { declaration }, Ct);

    [Fact]
    public async Task Documents_are_checked_by_their_contents_and_listed_against_what_is_required()
    {
        var (teacher, _) = await ReadyToUpload(tsc: "123456");

        var disguised = await Body(await Upload(teacher, "NationalId", "MZ not really a PDF"u8.ToArray(), "id.pdf"));
        disguised.GetProperty("errors").GetProperty("file")[0].GetString()!.ShouldContain("do not match");
        (await Body(await Upload(teacher, "NationalId", Pdf, "id.exe"))).GetProperty("errors").GetProperty("file")[0].GetString()!.ShouldContain(".pdf");

        var uploaded = await Upload(teacher, "NationalId", Pdf, "national-id.pdf");
        uploaded.StatusCode.ShouldBe(HttpStatusCode.OK);
        var app = await Body(uploaded);
        var doc = app.GetProperty("documents").EnumerateArray().ShouldHaveSingleItem();
        doc.GetProperty("fileName").GetString().ShouldBe("national-id.pdf");
        doc.GetProperty("status").GetString().ShouldBe("Pending");
        app.GetProperty("requiredDocuments").EnumerateArray()
            .Select(r => $"{r.GetProperty("type").GetString()}:{r.GetProperty("provided").GetBoolean()}")
            .ShouldBe(["NationalId:True", "Certificate:False", "TscCertificate:False", "GoodConduct:False"]);
        app.GetProperty("canSubmit").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task A_removed_document_takes_its_file_with_it()
    {
        var (teacher, _) = await ReadyToUpload();
        var id = (await Body(await Upload(teacher, "Other", Pdf))).GetProperty("documents")[0].GetProperty("id").GetGuid();
        var key = await InDb(db => db.Set<TeacherDocument>().Where(d => d.Id == id).Select(d => d.StorageKey).SingleAsync(Ct));

        File.Exists(System.IO.Path.Combine(factory.StorageRoot, key)).ShouldBeTrue();
        (await Body(await teacher.DeleteAsync($"{Path}/documents/{id}", Ct))).GetProperty("documents").GetArrayLength().ShouldBe(0);
        await factory.DispatchOutboxAsync();
        File.Exists(System.IO.Path.Combine(factory.StorageRoot, key)).ShouldBeFalse();

        var (other, _) = await ReadyToUpload();
        var theirs = (await Body(await Upload(other, "Other", Pdf))).GetProperty("documents")[0].GetProperty("id").GetGuid();
        (await Code(await teacher.DeleteAsync($"{Path}/documents/{theirs}", Ct))).ShouldBe("people.document_not_found", "only your own documents");
    }

    [Fact]
    public async Task An_application_is_submitted_only_when_complete_and_declared_then_reviewers_can_open_its_documents()
    {
        var (teacher, user) = await ReadyToUpload();
        var (reviewer, reviewerUser) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var idDoc = (await Body(await Upload(teacher, "NationalId", Pdf, "id.pdf"))).GetProperty("documents")[0].GetProperty("id").GetGuid();
        await Upload(teacher, "Certificate", Pdf, "bed.pdf");

        (await Code(await Submit(teacher))).ShouldBe("people.application_incomplete", "no certificate of good conduct yet");

        var applicationId = await InDb(db => db.Set<TeacherApplication>().Where(a => a.TeacherUserId == user.Id).Select(a => a.Id).SingleAsync(Ct));
        var file = $"/api/v1/admin/teacher-applications/{applicationId}/documents/{idDoc}/file";
        (await reviewer.GetAsync(file, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "drafts stay private to the applicant");

        (await Body(await Upload(teacher, "GoodConduct", Pdf, "dci.pdf"))).GetProperty("canSubmit").GetBoolean().ShouldBeTrue();
        (await Code(await Submit(teacher, declaration: false))).ShouldBe("common.validation_failed");
        var submitted = await Body(await Submit(teacher));
        submitted.GetProperty("status").GetString().ShouldBe("Submitted");
        submitted.GetProperty("isEditable").GetBoolean().ShouldBeFalse();
        (await Code(await Upload(teacher, "Other", Pdf))).ShouldBe("people.application_not_editable");

        var opened = await reviewer.GetAsync(file, Ct);
        opened.StatusCode.ShouldBe(HttpStatusCode.OK);
        opened.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        opened.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await opened.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Pdf);

        var views = await InDb(db => db.Set<AuditEntry>().Where(e => e.Action == "teacher.document_view" && e.TargetId == idDoc.ToString()).ToListAsync(Ct));
        views.ShouldHaveSingleItem().ActorUserId.ShouldBe(reviewerUser.Id);
        (await InDb(db => db.Set<AuditEntry>().AnyAsync(e => e.Action == "teacher.application_submit" && e.ActorUserId == user.Id, Ct))).ShouldBeTrue();

        (await reviewer.GetAsync($"/api/v1/admin/teacher-applications/{Guid.CreateVersion7()}/documents/{idDoc}/file", Ct)).StatusCode
            .ShouldBe(HttpStatusCode.NotFound, "the document must belong to the application named");
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }
}
