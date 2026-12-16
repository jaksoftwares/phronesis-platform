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

/// <summary>Onboarding after approval (P3.8) and suspension or revocation (P3.9).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class TeacherOnboardingTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/teacher-application";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await InDb(db => db.Database.ExecuteSqlRawAsync(
            "DELETE FROM compliance.agreement_acceptances WHERE legal_document_id IN (SELECT id FROM compliance.legal_documents WHERE kind = 'TeacherAgreement'); " +
            "DELETE FROM compliance.legal_documents WHERE kind = 'TeacherAgreement';", Ct));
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

    /// <summary>A teacher whose application has been approved (set up directly; the review itself is covered elsewhere).</summary>
    private async Task<(HttpClient Client, User User)> ApprovedTeacher()
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await InDb(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            var profile = TeacherProfile.Start(user.Id);
            profile.UpdateDetails(new DateOnly(1985, 6, 20), 27, "0733444555", "Physics teacher", 14, null, [new("BEd", "Moi University", 2009)], DateOnly.FromDateTime(now.UtcDateTime));
            profile.SetCompetences([new(10, "physics")]);
            profile.MarkVerified();
            var application = TeacherApplication.Start(user.Id, now);
            application.Submit(now);
            application.AssignTo(Guid.CreateVersion7(), now);
            application.Approve(Guid.CreateVersion7(), "Approved", now);
            db.AddRange(profile, application);
            application.ClearDomainEvents();
            return await db.SaveChangesAsync(Ct);
        });
        return (client, user);
    }

    private static async Task<int> PublishAgreement(HttpClient superAdmin, string title = "Teacher agreement")
    {
        var published = await superAdmin.PostAsJsonAsync("/api/v1/admin/legal-documents", new
        {
            kind = "TeacherAgreement",
            title,
            body = "## Conduct\n\nTreat every learner with respect.\n\n## Safeguarding\n\nReport any concern.",
            changeSummary = (string?)null,
        }, Ct);
        published.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await Body(published)).GetProperty("version").GetInt32();
    }

    [Fact]
    public async Task An_approved_teacher_accepts_the_current_teacher_agreement_and_waits_for_the_fee()
    {
        var (teacher, user) = await ApprovedTeacher();
        var (superAdmin, _) = await factory.SignInAsAsync(Roles.SuperAdmin);

        var before = await teacher.GetFromJsonAsync<JsonElement>(Mine, Ct);
        before.GetProperty("teacherStatus").GetString().ShouldBe("Verified");
        before.GetProperty("onboarding").GetProperty("agreementVersion").ValueKind.ShouldBe(JsonValueKind.Null, "not published yet");
        (await Code(await teacher.PostAsJsonAsync($"{Mine}/agreement", new { version = 1 }, Ct))).ShouldBe("legal.not_published");

        var version = await PublishAgreement(superAdmin);
        (await teacher.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("pendingAgreements").EnumerateArray()
            .ShouldNotContain(p => p.GetProperty("kind").GetString() == "TeacherAgreement", "only teachers in onboarding accept it, in the Arena");
        (await Body(await factory.CreateClient().GetAsync("/api/v1/legal/teacher-agreement", Ct))).GetProperty("version").GetInt32().ShouldBe(version);

        (await Code(await teacher.PostAsJsonAsync($"{Mine}/agreement", new { version = version + 1 }, Ct))).ShouldBe("common.validation_failed");
        var accepted = await Body(await teacher.PostAsJsonAsync($"{Mine}/agreement", new { version }, Ct));
        accepted.GetProperty("teacherStatus").GetString().ShouldBe("Onboarding");
        accepted.GetProperty("onboarding").GetProperty("agreementAccepted").GetBoolean().ShouldBeTrue();
        accepted.GetProperty("onboarding").GetProperty("feePaid").GetBoolean().ShouldBeFalse();

        (await teacher.GetFromJsonAsync<JsonElement[]>("/api/v1/me/agreements", Ct))!
            .ShouldContain(a => a.GetProperty("kind").GetString() == "TeacherAgreement" && a.GetProperty("version").GetInt32() == version);
        (await Code(await teacher.PostAsJsonAsync($"{Mine}/agreement", new { version }, Ct))).ShouldBe("people.teacher_not_awaiting_agreement");
        (await InDb(db => db.Set<AuditEntry>().AnyAsync(e => e.Action == "teacher.agreement_accept" && e.ActorUserId == user.Id && e.TargetId == user.Id.ToString(), Ct))).ShouldBeTrue();
    }

    [Fact]
    public async Task Staff_suspend_reinstate_and_revoke_with_a_reason_the_teacher_is_told()
    {
        var (teacher, user) = await ApprovedTeacher();
        var (admin, adminUser) = await factory.SignInAsAsync(Roles.Admin);
        var path = $"/api/v1/admin/teachers/{user.Id}";

        (await Body(await admin.GetAsync(path, Ct))).GetProperty("canSuspend").GetBoolean().ShouldBeTrue();
        (await Code(await admin.PostAsJsonAsync($"{path}/standing", new { action = "Suspend", reason = " " }, Ct))).ShouldBe("common.validation_failed");

        var suspended = await Body(await admin.PostAsJsonAsync($"{path}/standing", new { action = "Suspend", reason = "A complaint is being looked into." }, Ct));
        suspended.GetProperty("status").GetString().ShouldBe("Suspended");
        suspended.GetProperty("changedBy").GetString().ShouldBe(adminUser.DisplayName);
        await factory.DispatchOutboxAsync();
        var email = factory.Emails.To(user.Email).Last(m => m.Subject == "Your teaching on Phronesis is suspended");
        email.HtmlBody.ShouldContain("A complaint is being looked into.");

        var mine = await teacher.GetFromJsonAsync<JsonElement>(Mine, Ct);
        mine.GetProperty("teacherStatus").GetString().ShouldBe("Suspended");
        mine.GetProperty("standingReason").GetString().ShouldBe("A complaint is being looked into.");
        (await Code(await teacher.PostAsJsonAsync($"{Mine}/agreement", new { version = 1 }, Ct))).ShouldBe("people.teacher_not_awaiting_agreement");

        (await Body(await admin.PostAsJsonAsync($"{path}/standing", new { action = "Reinstate", reason = "No concerns found." }, Ct)))
            .GetProperty("status").GetString().ShouldBe("Verified", "back where they were");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).ShouldContain(m => m.Subject == "Your suspension has been lifted");

        var revoked = await Body(await admin.PostAsJsonAsync($"{path}/standing", new { action = "Revoke", reason = "Repeated breaches of the code of conduct." }, Ct));
        revoked.GetProperty("status").GetString().ShouldBe("Revoked");
        revoked.GetProperty("canReinstate").GetBoolean().ShouldBeFalse();
        (await Code(await admin.PostAsJsonAsync($"{path}/standing", new { action = "Reinstate", reason = "Mistake" }, Ct))).ShouldBe("people.teacher_not_suspended");

        var changes = await InDb(db => db.Set<AuditEntry>().CountAsync(e => e.Action == "teachers.standing_change" && e.TargetId == user.Id.ToString(), Ct));
        changes.ShouldBe(3);
    }

    [Fact]
    public async Task Nobody_changes_their_own_standing_and_applicants_are_not_suspended()
    {
        var (both, bothUser) = await factory.SignInAsAsync(Roles.Teacher, Roles.SafeguardingLead);
        await InDb(async db =>
        {
            var p = TeacherProfile.Start(bothUser.Id);
            p.MarkVerified();
            db.Add(p);
            return await db.SaveChangesAsync(Ct);
        });
        (await Code(await both.PostAsJsonAsync($"/api/v1/admin/teachers/{bothUser.Id}/standing", new { action = "Suspend", reason = "Me" }, Ct)))
            .ShouldBe("people.teacher_standing_self");

        var (applicant, applicantUser) = await factory.SignInAsAsync(Roles.Teacher);
        await applicant.PutAsJsonAsync($"{Mine}/details", new
        {
            dateOfBirth = "1990-01-01", countyCode = 47, phoneNumber = "0712345678", bio = new string('x', 60), yearsOfExperience = 2, tscNumber = (string?)null,
            qualifications = new[] { new { title = "BEd", institution = "KU", yearCompleted = 2014 } },
        }, Ct);
        (await Code(await both.PostAsJsonAsync($"/api/v1/admin/teachers/{applicantUser.Id}/standing", new { action = "Suspend", reason = "x" }, Ct)))
            .ShouldBe("people.teacher_cannot_suspend");
        (await both.GetAsync($"/api/v1/admin/teachers/{Guid.CreateVersion7()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
