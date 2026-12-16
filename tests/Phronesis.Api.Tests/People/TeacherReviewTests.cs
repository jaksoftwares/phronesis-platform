using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.People;

/// <summary>The reviewer workflow (P3.7, P3.F3) and the Phase 3 review journey up to approval.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class TeacherReviewTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/teacher-application";
    private const string Queue = "/api/v1/admin/teacher-applications";
    private const string MeetLink = "https://meet.google.com/abc-defg-hij";

    private static readonly byte[] Pdf = [.. "%PDF-1.7\n"u8.ToArray(), .. new byte[100]];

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
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = 'teacher-applications'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static async Task Upload(HttpClient client, string type)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(type), "type");
        var file = new ByteArrayContent(Pdf);
        file.Headers.ContentType = new("application/pdf");
        form.Add(file, "file", $"{type}.pdf");
        (await client.PostAsync($"{Mine}/documents", form, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>A teacher with a complete application, submitted unless <paramref name="submit"/> is false.</summary>
    private async Task<(HttpClient Client, User User, Guid ApplicationId)> Applicant(bool submit = true, params RoleDefinition[] extraRoles)
    {
        var (teacher, user) = await factory.SignInAsAsync([Roles.Teacher, .. extraRoles]);
        (await teacher.PutAsJsonAsync($"{Mine}/details", new
        {
            dateOfBirth = "1988-03-09",
            countyCode = 39,
            phoneNumber = "0722111222",
            bio = "I teach Chemistry and Biology to Senior School learners and run a school science club.",
            yearsOfExperience = 11,
            tscNumber = (string?)null,
            qualifications = new[] { new { title = "BSc Education (Chemistry)", institution = "Moi University", yearCompleted = 2012 } },
        }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await teacher.PutAsJsonAsync($"{Mine}/competences", new { competences = new[] { new { grade = 10, subjectCode = "chemistry" } } }, Ct);
        foreach (var type in new[] { "NationalId", "Certificate", "GoodConduct" })
        {
            await Upload(teacher, type);
        }

        if (submit)
        {
            (await teacher.PostAsJsonAsync($"{Mine}/submit", new { declaration = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var id = await InDb(db => db.Set<TeacherApplication>().Where(a => a.TeacherUserId == user.Id).Select(a => a.Id).SingleAsync(Ct));
        return (teacher, user, id);
    }

    private static Task<HttpResponseMessage> Decide(HttpClient reviewer, Guid id, string decision, string note) =>
        reviewer.PostAsJsonAsync($"{Queue}/{id}/decision", new { decision, note }, Ct);

    private static async Task<Guid> DocumentId(JsonElement review, string type) =>
        await Task.FromResult(review.GetProperty("documents").EnumerateArray().Last(d => d.GetProperty("type").GetString() == type).GetProperty("id").GetGuid());

    private async Task<IReadOnlyList<string>> SubjectsTo(string email)
    {
        await factory.DispatchOutboxAsync();
        return factory.Emails.To(email).Select(m => m.Subject).ToList();
    }

    [Fact]
    public async Task A_teacher_applies_the_reviewer_requests_changes_then_interviews_and_approves()
    {
        var (teacher, user, id) = await Applicant();
        var (reviewer, reviewerUser) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        (await SubjectsTo(user.Email)).ShouldContain("We've received your application to teach");

        var waiting = await Body(await reviewer.GetAsync($"{Queue}?stage=Waiting", Ct));
        waiting.GetProperty("data").EnumerateArray().ShouldContain(i => i.GetProperty("id").GetGuid() == id);

        var review = await Body(await reviewer.PostAsync($"{Queue}/{id}/assign", null, Ct));
        review.GetProperty("status").GetString().ShouldBe("UnderReview");
        review.GetProperty("assignedToYou").GetBoolean().ShouldBeTrue();
        review.GetProperty("approvalBlockers").GetArrayLength().ShouldBe(2, "documents to accept and the checklist");
        (await Code(await Decide(reviewer, id, "Approve", "Looks good"))).ShouldBe("people.approval_blocked");

        // Turn down the ID and send it back.
        var idDoc = await DocumentId(review, "NationalId");
        (await Code(await reviewer.PutAsJsonAsync($"{Queue}/{id}/documents/{idDoc}/review", new { accepted = false, note = " " }, Ct)))
            .ShouldBe("common.validation_failed");
        await reviewer.PutAsJsonAsync($"{Queue}/{id}/documents/{idDoc}/review", new { accepted = false, note = "The photo is unreadable." }, Ct);
        (await Decide(reviewer, id, "RequestChanges", "Please upload a clear copy of your ID.")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SubjectsTo(user.Email)).ShouldContain("Your application to teach needs some changes");
        factory.Emails.To(user.Email).Last(m => m.Subject == "Your application to teach needs some changes").HtmlBody.ShouldContain("Please upload a clear copy of your ID.");

        var mine = await teacher.GetFromJsonAsync<JsonElement>(Mine, Ct);
        mine.GetProperty("status").GetString().ShouldBe("ChangesRequested");
        mine.GetProperty("canSubmit").GetBoolean().ShouldBeFalse("the turned-down ID no longer counts");
        mine.GetProperty("documents").EnumerateArray().Single(d => d.GetProperty("status").GetString() == "Rejected")
            .GetProperty("reviewNote").GetString().ShouldBe("The photo is unreadable.");

        // The applicant replaces it and sends the application again: it returns to the same reviewer.
        await Upload(teacher, "NationalId");
        (await teacher.DeleteAsync($"{Mine}/documents/{idDoc}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await teacher.PostAsJsonAsync($"{Mine}/submit", new { declaration = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SubjectsTo(user.Email)).ShouldContain("We've received your updated application");
        var back = (await Body(await reviewer.GetAsync($"{Queue}?stage=Waiting&mine=true", Ct))).GetProperty("data").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);
        back.GetProperty("submissions").GetInt32().ShouldBe(2);

        review = await Body(await reviewer.PostAsync($"{Queue}/{id}/assign", null, Ct));
        (await Code(await reviewer.PutAsJsonAsync($"{Queue}/{id}/interview", new { at = DateTimeOffset.UtcNow.AddDays(2), meetLink = "https://zoom.us/j/1" }, Ct)))
            .ShouldBe("common.validation_failed");
        // As the console sends it: Kenya time with its +03:00 offset.
        var at = DateTimeOffset.UtcNow.AddDays(2).ToOffset(TimeSpan.FromHours(3));
        review = await Body(await reviewer.PutAsJsonAsync($"{Queue}/{id}/interview", new { at = at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture), meetLink = MeetLink }, Ct));
        review.GetProperty("status").GetString().ShouldBe("InterviewScheduled");
        (await SubjectsTo(user.Email)).ShouldContain("You're invited to an interview");
        factory.Emails.To(user.Email).Last(m => m.Subject == "You're invited to an interview").HtmlBody.ShouldContain(MeetLink);
        (await teacher.GetFromJsonAsync<JsonElement>(Mine, Ct)).GetProperty("interview").GetProperty("meetLink").GetString().ShouldBe(MeetLink);

        foreach (var doc in review.GetProperty("documents").EnumerateArray().Where(d => d.GetProperty("status").GetString() == "Pending"))
        {
            (await reviewer.PutAsJsonAsync($"{Queue}/{id}/documents/{doc.GetProperty("id").GetGuid()}/review", new { accepted = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        review = await Body(await reviewer.PutAsJsonAsync($"{Queue}/{id}/checklist", new
        {
            checks = new[] { "IdentityConfirmed", "QualificationsConfirmed", "TscConfirmed", "GoodConductConfirmed", "CompetencesFit" },
        }, Ct));
        review.GetProperty("checklist").EnumerateArray().Select(c => c.GetProperty("check").GetString()).ShouldNotContain("TscConfirmed", "no TSC number was given");
        review.GetProperty("approvalBlockers").GetArrayLength().ShouldBe(0);

        review = await Body(await Decide(reviewer, id, "Approve", "Strong subject knowledge; good interview."));
        review.GetProperty("status").GetString().ShouldBe("Approved");
        review.GetProperty("teacherStatus").GetString().ShouldBe("Verified");
        (await SubjectsTo(user.Email)).ShouldContain("Your application to teach has been approved");

        mine = await teacher.GetFromJsonAsync<JsonElement>(Mine, Ct);
        mine.GetProperty("status").GetString().ShouldBe("Approved");
        mine.GetProperty("teacherStatus").GetString().ShouldBe("Verified");
        mine.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("status").GetString()).ShouldBe([
            "Draft", "Submitted", "UnderReview", "ChangesRequested", "Submitted", "UnderReview", "InterviewScheduled", "Approved",
        ]);

        var decisions = await InDb(db => db.Set<AuditEntry>().Where(e => e.Action == "teachers.application_decide" && e.TargetId == id.ToString()).ToListAsync(Ct));
        decisions.Count.ShouldBe(2);
        decisions.ShouldAllBe(e => e.ActorUserId == reviewerUser.Id);

        var history = (await Body(await reviewer.GetAsync($"/api/v1/admin/teachers/{user.Id}/audit?size=100", Ct))).GetProperty("data").EnumerateArray().ToList();
        new[]
        {
            "teacher.application_submit", "teachers.application_assign", "teachers.interview_schedule", "teachers.application_checklist", "teachers.application_decide",
        }.Except(history.Select(h => h.GetProperty("action").GetString()!)).ShouldBeEmpty();
        history.ShouldContain(h => h.GetProperty("targetId").GetString() == idDoc.ToString() && h.GetProperty("action").GetString() == "teachers.document_review",
            "the document was deleted, but not what was decided about it");
    }

    [Fact]
    public async Task Only_the_assigned_reviewer_acts_but_another_can_take_over_and_anyone_can_leave_a_note()
    {
        var (_, user, id) = await Applicant();
        var (first, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var (second, secondUser) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        await first.PostAsync($"{Queue}/{id}/assign", null, Ct);

        (await Code(await Decide(second, id, "Reject", "No"))).ShouldBe("people.application_not_assigned_to_you");
        var noted = await Body(await second.PostAsJsonAsync($"{Queue}/{id}/notes", new { text = "Knows the applicant's school; no concerns." }, Ct));
        noted.GetProperty("notes")[0].GetProperty("author").GetString().ShouldBe(secondUser.DisplayName);
        (await InDb(db => db.Set<AuditEntry>().SingleAsync(e => e.Action == "teachers.application_note" && e.TargetId == id.ToString(), Ct))).After
            .ShouldBeNull("the words stay with the application");

        (await Body(await second.PostAsync($"{Queue}/{id}/assign", null, Ct))).GetProperty("assignedToYou").GetBoolean().ShouldBeTrue();
        (await Code(await Decide(first, id, "Reject", "No"))).ShouldBe("people.application_not_assigned_to_you");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).ShouldNotContain(m => m.HtmlBody.Contains("Knows the applicant", StringComparison.Ordinal), "notes are internal");
        (await Decide(second, id, "Reject", "Your qualifications are outside the subjects you chose.")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SubjectsTo(user.Email)).ShouldContain("Your application to teach was not approved");
    }

    [Fact]
    public async Task Drafts_stay_out_of_the_queue_and_nobody_reviews_their_own_application()
    {
        var (_, _, draftId) = await Applicant(submit: false);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        (await reviewer.GetAsync($"{Queue}/{draftId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Code(await reviewer.PostAsync($"{Queue}/{draftId}/assign", null, Ct))).ShouldBe("people.application_not_found");

        var (both, _, ownId) = await Applicant(submit: true, Roles.AcademicReviewer);
        (await Code(await both.PostAsync($"{Queue}/{ownId}/assign", null, Ct))).ShouldBe("people.review_own_application");
        (await Code(await both.PostAsJsonAsync($"{Queue}/{ownId}/notes", new { text = "Me" }, Ct))).ShouldBe("people.review_own_application");
    }
}
