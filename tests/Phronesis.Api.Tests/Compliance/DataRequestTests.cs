using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Classes;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Compliance;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Compliance;

/// <summary>Copies of one's data and deletions (P10.4), from asking to done.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class DataRequestTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/data-requests";
    private const string Desk = "/api/v1/admin/data-requests";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[64]];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ClassSetup.ReleaseAsync(factory);
        await SqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'support'");
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private Task<int> SqlAsync(FormattableString sql) => InDb(db => db.Database.ExecuteSqlAsync(sql, Ct));

    private Task<DataRequest> RequestAsync(Guid id) => InDb(db => db.Set<DataRequest>().AsNoTracking().SingleAsync(r => r.Id == id, Ct));

    private Task<User> UserAsync(Guid id) => InDb(db => db.Set<User>().AsNoTracking().SingleAsync(u => u.Id == id, Ct));

    /// <summary>What the background schedule does, until nothing is waiting; then the notices it causes.</summary>
    private async Task RunAsync()
    {
        var runner = factory.Services.GetRequiredService<DataRequestRunner>();
        while (await runner.RunNextAsync(Ct))
        {
        }

        await factory.DispatchOutboxAsync();
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(status, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<string?> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString();

    private static async Task<Guid> AskAsync(HttpClient client, Guid? learnerId = null, string? reason = null) =>
        (await Body(await client.PostAsJsonAsync($"{Mine}/deletion", new { learnerId, reason }, Ct), HttpStatusCode.Accepted)).GetProperty("id").GetGuid();

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient staff, Guid id, string? guardianAgreement = null) =>
        staff.PostAsJsonAsync($"{Desk}/{id}/approve", new { guardianAgreement }, Ct);

    private static async Task<List<string>> BlockersAsync(HttpClient staff, Guid id) =>
        (await Body(await staff.GetAsync($"{Desk}/{id}", Ct))).GetProperty("blockers").EnumerateArray().Select(b => b.GetString()!).ToList();

    // ---------------------------------------------------------------- a copy

    [Fact]
    public async Task A_copy_is_made_for_the_person_alone_and_kept_for_a_week()
    {
        var (learner, learnerUser, _, _, guardianUser) = await ClassSetup.FamilyAsync(factory);
        var (stranger, _) = await factory.SignInAsAsync(Roles.Learner);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Technical"), "category" }, { new StringContent("Page is blank"), "subject" }, { new StringContent("The library page is blank."), "body" },
            { new ByteArrayContent(Png), "files", "my screen.png" },
        };
        (await learner.PostAsync("/api/v1/me/support-tickets", form, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var asked = await Body(await learner.PostAsync($"{Mine}/copy", null, Ct), HttpStatusCode.Accepted);
        var id = asked.GetProperty("id").GetGuid();
        (asked.GetProperty("status").GetString(), asked.GetProperty("canWithdraw").GetBoolean()).ShouldBe(("Queued", false));
        (await Code(await learner.PostAsync($"{Mine}/copy", null, Ct))).ShouldBe("privacy.already_requested");
        (await Code(await learner.GetAsync($"{Mine}/{id}/file", Ct))).ShouldBe("privacy.copy_not_ready");

        await RunAsync();
        factory.Emails.To(learnerUser.Email).ShouldContain(m => m.Subject == "The copy of your data is ready");
        (await Code(await learner.PostAsync($"{Mine}/copy", null, Ct))).ShouldBe("privacy.copy_made_today");
        (await stranger.GetAsync($"{Mine}/{id}/file", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var file = await learner.GetAsync($"{Mine}/{id}/file", Ct);
        file.StatusCode.ShouldBe(HttpStatusCode.OK);
        file.Headers.CacheControl!.NoStore.ShouldBeTrue();
        using (var zip = new ZipArchive(await file.Content.ReadAsStreamAsync(Ct)))
        {
            zip.Entries.Select(e => e.FullName).ShouldContain("README.txt");
            zip.Entries.Select(e => e.FullName).ShouldContain("learner-profile.json");
            zip.Entries.Select(e => e.FullName).ShouldContain("help-requests.json");
            zip.Entries.ShouldNotContain(e => e.FullName == "teacher-profile.json", "subjects with nothing in them are left out");
            zip.Entries.Single(e => e.FullName.StartsWith("files/", StringComparison.Ordinal)).FullName.ShouldBe("files/help-requests/01-my screen.png");
            using var account = new StreamReader(zip.GetEntry("account.json")!.Open());
            var text = await account.ReadToEndAsync(Ct);
            text.ShouldContain(learnerUser.Email);
            using var family = new StreamReader(zip.GetEntry("family.json")!.Open());
            (await family.ReadToEndAsync(Ct)).ShouldNotContain(guardianUser.Email, customMessage: "other people's addresses are theirs");
        }

        // Past its week: the file goes, and the person can ask again.
        var key = (await RequestAsync(id)).FileKey!;
        var past = factory.Time.GetUtcNow().AddMinutes(-1);
        await SqlAsync($"UPDATE compliance.data_requests SET expires_at = {past} WHERE id = {id}");
        (await factory.Services.GetRequiredService<DataRequestRunner>().ClearOldAsync(Ct)).ShouldBeGreaterThan(0);
        (await RequestAsync(id)).Status.ShouldBe(DataRequestStatus.Expired);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IFileStorage>().OpenReadAsync(key, Ct)).ShouldBeNull();
        }

        (await Code(await learner.GetAsync($"{Mine}/{id}/file", Ct))).ShouldBe("privacy.copy_not_ready");
        (await learner.PostAsync($"{Mine}/copy", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    // ---------------------------------------------------------------- a deletion

    [Fact]
    public async Task A_guardian_has_a_childs_account_deleted_with_staffs_approval()
    {
        var (learner, learnerUser, learnerId, guardian, guardianUser) = await ClassSetup.FamilyAsync(factory);
        var (admin, adminUser) = await factory.SignInAsAsync(Roles.Admin);
        var (stranger, _) = await factory.SignInAsAsync(Roles.Guardian);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Other"), "category" }, { new StringContent("A private matter"), "subject" }, { new StringContent("Something private."), "body" },
            { new ByteArrayContent(Png), "files", "private.png" },
        };
        (await learner.PostAsync("/api/v1/me/support-tickets", form, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await RunAsync();
        var stored = await InDb(db => db.Database.SqlQuery<string>(
            $"SELECT m.attachments -> 0 ->> 'key' AS \"Value\" FROM support.ticket_messages m WHERE m.author_user_id = {learnerUser.Id}").SingleAsync(Ct));

        (await Code(await stranger.PostAsJsonAsync($"{Mine}/deletion", new { learnerId }, Ct))).ShouldBe("privacy.not_your_learner");
        var id = await AskAsync(guardian, learnerId, "We are moving abroad.");
        (await Code(await learner.PostAsJsonAsync($"{Mine}/deletion", new { }, Ct))).ShouldBe("privacy.already_requested", "one at a time, whoever asks");
        (await Body(await learner.GetAsync(Mine, Ct)))[0].GetProperty("canWithdraw").GetBoolean().ShouldBeTrue("the learner sees it too");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(learnerUser.Email).ShouldContain(m => m.Subject == "We received a request to delete an account");
        factory.Emails.To(adminUser.Email).ShouldContain(m => m.Subject == $"Deletion request from {learnerUser.DisplayName}");

        var detail = await Body(await admin.GetAsync($"{Desk}/{id}", Ct));
        (detail.GetProperty("reason").GetString(), detail.GetProperty("needsGuardianAgreement").GetBoolean(), detail.GetProperty("blockers").GetArrayLength())
            .ShouldBe(("We are moving abroad.", false, 0), "the guardian asked, so no more agreement is needed");
        (await Body(await admin.GetAsync($"{Desk}?status=Requested&size=100", Ct))).GetProperty("data").EnumerateArray()
            .ShouldContain(r => r.GetProperty("id").GetGuid() == id);
        (await ApproveAsync(admin, id)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Code(await guardian.DeleteAsync($"{Mine}/{id}", Ct))).ShouldBe("privacy.request_not_waiting");

        await RunAsync();
        var gone = await UserAsync(learnerUser.Id);
        (gone.DisplayName, gone.Email, gone.Status).ShouldBe(("Deleted user", $"deleted-{gone.Id}@deleted.invalid", AccountStatus.Deactivated));
        (await learner.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "signed out at once");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IFileStorage>().OpenReadAsync(stored, Ct)).ShouldBeNull("their files are gone");
        }

        factory.Emails.To(learnerUser.Email).Count(m => m.Subject == "The account has been deleted").ShouldBe(1, "told at the old address");
        factory.Emails.To(guardianUser.Email).Count(m => m.Subject == "The account has been deleted").ShouldBe(1);
        factory.Emails.Sent.ShouldNotContain(m => m.To.Address.EndsWith("@deleted.invalid", StringComparison.Ordinal));

        var request = await RequestAsync(id);
        (request.Status, request.FarewellEmail, request.Reason, request.FilesToDelete.Count).ShouldBe((DataRequestStatus.Completed, null, null, 0), "nothing about them is left here either");
        (await InDb(db => db.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM audit.entries WHERE action = 'privacy.account_deleted' AND target_id = {learnerUser.Id.ToString()}").SingleAsync(Ct))).ShouldBe(1);
        (await Body(await guardian.GetAsync("/api/v1/me/linked-learners", Ct))).EnumerateArray().ShouldBeEmpty();

        // The address is free again.
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email = learnerUser.Email, password = "a long sentence for testing" }, Ct)).IsSuccessStatusCode.ShouldBeFalse();
        (await InDb(db => db.Set<User>().AnyAsync(u => u.NormalizedEmail == learnerUser.NormalizedEmail, Ct))).ShouldBeFalse();
    }

    [Fact]
    public async Task A_learner_under_18_who_asks_alone_needs_a_guardians_agreement_on_record()
    {
        var (learner, learnerUser, _, _, _) = await ClassSetup.FamilyAsync(factory);
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var id = await AskAsync(learner);
        (await Body(await admin.GetAsync($"{Desk}/{id}", Ct))).GetProperty("needsGuardianAgreement").GetBoolean().ShouldBeTrue();
        (await ApproveAsync(admin, id)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ApproveAsync(admin, id, "Mother agreed by phone on 16 December.")).StatusCode.ShouldBe(HttpStatusCode.OK);
        await RunAsync();
        (await UserAsync(learnerUser.Id)).DisplayName.ShouldBe("Deleted user");
    }

    [Fact]
    public async Task What_is_unsettled_blocks_a_deletion_also_after_approval()
    {
        var (_, _, _, guardian, guardianUser) = await ClassSetup.FamilyAsync(factory);
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var id = await AskAsync(guardian);
        (await BlockersAsync(admin, id)).ShouldHaveSingleItem().ShouldContain("only guardian");
        (await Code(await ApproveAsync(admin, id))).ShouldBe("privacy.deletion_blocked");

        // Another guardian takes over; then, after the approval, this one becomes a member of staff.
        await SqlAsync($"UPDATE people.guardian_links SET status = 'Ended', ended_at = now() WHERE guardian_user_id = {guardianUser.Id}");
        (await ApproveAsync(admin, id)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await SqlAsync($"""
            INSERT INTO access.user_roles (id, user_id, role_id, assigned_at, created_at, updated_at)
            SELECT gen_random_uuid(), {guardianUser.Id}, id, now(), now(), now() FROM access.roles WHERE key = 'support_agent'
            """);
        await RunAsync();
        (await UserAsync(guardianUser.Id)).DisplayName.ShouldBe(guardianUser.DisplayName, "nothing was removed");
        var request = (await Body(await admin.GetAsync($"{Desk}/{id}", Ct))).GetProperty("request");
        request.GetProperty("status").GetString().ShouldBe("Requested");
        request.GetProperty("problem").GetString()!.ShouldContain("member of staff");
        (await Body(await guardian.GetAsync(Mine, Ct)))[0].GetProperty("problem").ValueKind.ShouldBe(JsonValueKind.Null, "staff's business");
    }

    [Fact]
    public async Task Nobody_decides_on_their_own_request_and_one_can_be_taken_back_or_refused()
    {
        var (admin, adminUser) = await factory.SignInAsAsync(Roles.Admin);
        var (other, _) = await factory.SignInAsAsync(Roles.Admin);
        var own = await AskAsync(admin);
        (await Code(await ApproveAsync(admin, own))).ShouldBe("privacy.own_request");
        (await Code(await admin.PostAsJsonAsync($"{Desk}/{own}/refuse", new { reason = "No" }, Ct))).ShouldBe("privacy.own_request");
        (await BlockersAsync(other, own)).ShouldContain(b => b.Contains("member of staff", StringComparison.Ordinal));
        (await other.DeleteAsync($"{Mine}/{own}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "only the person takes it back");
        (await admin.DeleteAsync($"{Mine}/{own}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var again = await AskAsync(admin);
        (await other.PostAsJsonAsync($"{Desk}/{again}/refuse", new { reason = " " }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await other.PostAsJsonAsync($"{Desk}/{again}/refuse", new { reason = "Hand over your work first." }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Code(await ApproveAsync(other, again))).ShouldBe("privacy.request_not_waiting");
        (await Body(await admin.GetAsync(Mine, Ct)))[0].GetProperty("refusalReason").GetString().ShouldBe("Hand over your work first.");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(adminUser.Email).Single(m => m.Subject == "The account wasn't deleted").TextBody.ShouldContain("Hand over your work first.");
    }

    [Fact]
    public async Task Every_reason_to_wait_is_found()
    {
        var (_, teacher) = await ClassSetup.TeacherAsync(factory);
        var later = factory.Time.GetUtcNow().AddDays(1);
        var now = factory.Time.GetUtcNow();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var eraser = scope.ServiceProvider.GetRequiredService<Phronesis.Application.Compliance.IAccountEraser>();
        (await eraser.CheckAsync(teacher.Id, now, Ct)).Blockers.ShouldBeEmpty();
        (await eraser.CheckAsync(teacher.Id, now, Ct)).Notes.ShouldBeEmpty();

        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlAsync($"SET LOCAL session_replication_role = replica", Ct);
        await db.Database.ExecuteSqlAsync($"UPDATE people.teachers SET status = 'Suspended' WHERE user_id = {teacher.Id}", Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO classes.class_sessions (id, offering_id, teacher_user_id, created_by_user_id, kind, status, starts_at, ends_at, capacity, seats_taken, last_reminder, created_at, updated_at)
            VALUES (gen_random_uuid(), gen_random_uuid(), {teacher.Id}, {teacher.Id}, 'Group', 'Open', {now}, {later}, 5, 0, 0, {now}, {now})
            """, Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO classes.teacher_earnings (id, session_id, offering_id, teacher_user_id, kind, class_kind, status, learners, minutes, gross, fee, net, session_starts_at, created_at, updated_at)
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), {teacher.Id}, 'Session', 'Group', 'Earned', 1, 60, 1, 0, 1, {now}, {now}, {now})
            """, Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO classes.incidents (id, session_id, offering_id, teacher_user_id, raised_by_user_id, raised_by, kind, status, description, raised_at, created_at, updated_at)
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), {teacher.Id}, gen_random_uuid(), 'Learner', 'Concern', 'Open', 'x', {now}, {now}, {now})
            """, Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO booking.bookings (id, session_id, offering_id, teacher_user_id, learner_user_id, booked_by_user_id, kind, status, starts_at, ends_at, requested_at,
                credit_returned, late_cancellation, reschedules, teacher_no_show, created_at, updated_at)
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), {teacher.Id}, {teacher.Id}, 'Group', 'Scheduled', {now}, {later}, {now}, false, false, 0, false, {now}, {now})
            """, Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO commerce.orders (id, payer_id, for_user_id, status, currency, total, amount_paid, amount_refunded, invoice_number, issued_at, due_at, items, created_at, updated_at)
            VALUES (gen_random_uuid(), {teacher.Id}, {teacher.Id}, 'AwaitingConfirmation', 'KES', 1, 0, 0, 999999999, {now}, {later}, jsonb_build_array(), {now}, {now})
            """, Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO commerce.subscriptions (id, user_id, order_id, plan_id, plan_code, plan_name, status, starts_at, ends_at, created_at, updated_at)
            VALUES (gen_random_uuid(), {teacher.Id}, gen_random_uuid(), gen_random_uuid(), 'x', 'x', 'Active', {now}, {later}, {now}, {now})
            """, Ct);

        var check = await eraser.CheckAsync(teacher.Id, now, Ct);
        check.Blockers.Count.ShouldBe(5, string.Join('\n', check.Blockers));
        check.Notes.Count.ShouldBe(2, string.Join('\n', check.Notes));
        await transaction.RollbackAsync(Ct);
    }
}
