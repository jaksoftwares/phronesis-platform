using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Classes;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Administration;
using Phronesis.Application.Auditing;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Administration;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;

namespace Phronesis.Api.Tests.Auditing;

/// <summary>The audit trail (P10.3). The database is shared, so entries are found by ids made here.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AuditTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Log = "/api/v1/admin/audit-logs";
    private const string Retention = "/api/v1/admin/retention";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ClassSetup.ReleaseAsync(factory);
        await ClearAsync();
    }

    /// <summary>Left on, or with a run recorded, it would change the next test.</summary>
    public ValueTask DisposeAsync() => new(ClearAsync());

    private async Task ClearAsync()
    {
        await SqlAsync($"DELETE FROM admin.system_settings");
        await SqlAsync($"DELETE FROM audit.entries WHERE action = 'retention.run'");
        factory.Services.GetRequiredService<IPlatformConfiguration>().Invalidate();
    }

    private async Task SqlAsync(FormattableString sql) => await InDb(db => db.Database.ExecuteSqlAsync(sql));

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<List<string>> ActionsAsync(HttpClient client, string path) =>
        (await Ok(client.GetAsync(path, Ct))).GetProperty("data").EnumerateArray().Select(e => e.GetProperty("action").GetString()!).ToList();

    private async Task<Guid> EntryAsync(string action, Guid? actor, string? type, string? target, DateTimeOffset at, string? before = null, string? after = null)
    {
        var entry = new AuditEntry
        {
            Id = Guid.CreateVersion7(), OccurredAt = at, ActorUserId = actor, Action = action, TargetType = type, TargetId = target, Before = before, After = after,
            IpAddress = "203.0.113.9", CorrelationId = "corr-1",
        };
        await InDb(db => { db.Add(entry); return db.SaveChangesAsync(Ct); });
        return entry.Id;
    }

    // ---------------------------------------------------------------- search

    [Fact]
    public async Task The_audit_trail_is_searched_by_person_record_action_and_day()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (_, actor) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var target = Guid.NewGuid().ToString();
        // 21:00 UTC is midnight in Nairobi: the first entry is on 2 March, the second a second earlier on 1 March.
        var midnight = new DateTimeOffset(2015, 3, 1, 21, 0, 0, TimeSpan.Zero);
        var newer = await EntryAsync("payments.confirm", actor.Id, "PaymentSubmission", target, midnight,
            """{"status":"Submitted","amount":100,"note":null}""", """{"status":"Confirmed","amount":100,"items":["a"]}""");
        await EntryAsync("payments.reject", actor.Id, "PaymentSubmission", target, midnight.AddSeconds(-1));
        await EntryAsync("paymentsx.other", actor.Id, "Order", target, midnight.AddSeconds(-2));

        var who = $"{Log}?actorId={actor.Id}";
        (await ActionsAsync(admin, who)).ShouldBe(["payments.confirm", "payments.reject", "paymentsx.other"], "newest first");
        (await ActionsAsync(admin, $"{who}&area=payments")).ShouldBe(["payments.confirm", "payments.reject"], "an area is a whole word");
        (await ActionsAsync(admin, $"{who}&action=payments.reject")).ShouldBe(["payments.reject"]);
        (await ActionsAsync(admin, $"{Log}?targetType=Order&targetId={target}")).ShouldBe(["paymentsx.other"]);
        (await ActionsAsync(admin, $"{who}&from=2015-03-02&to=2015-03-02")).ShouldBe(["payments.confirm"]);
        (await ActionsAsync(admin, $"{who}&to=2015-03-01")).ShouldBe(["payments.reject", "paymentsx.other"]);
        (await ActionsAsync(admin, $"{who}&action=payments.confrm")).ShouldBeEmpty("a typo doesn't show everything");
        (await ActionsAsync(admin, $"{who}&size=1&page=2")).ShouldBe(["payments.reject"]);
        (await admin.GetAsync($"{Log}?from=2015-03-02&to=2015-03-01", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var detail = await Ok(admin.GetAsync($"{Log}/{newer}", Ct));
        (detail.GetProperty("actorEmail").GetString(), detail.GetProperty("ipAddress").GetString(), detail.GetProperty("correlationId").GetString())
            .ShouldBe((actor.Email, "203.0.113.9", "corr-1"));
        detail.GetProperty("entry").GetProperty("actorName").GetString().ShouldBe(actor.DisplayName);
        detail.GetProperty("entry").GetProperty("changes").EnumerateArray()
            .Select(c => (c.GetProperty("field").GetString(), c.GetProperty("before").GetString(), c.GetProperty("after").GetString()))
            .ShouldBe([("status", "Submitted", "Confirmed"), ("items", null, """["a"]""")], ignoreOrder: true, "the amount stayed the same");
        (await admin.GetAsync($"{Log}/{Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var filters = await Ok(admin.GetAsync($"{Log}/filters", Ct));
        filters.GetProperty("areas").EnumerateArray().Select(a => a.GetString()).ShouldContain("payments");
        filters.GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ShouldContain("payments.confirm");
        filters.GetProperty("targetTypes").EnumerateArray().Select(a => a.GetString()).ShouldContain("PaymentSubmission");
    }

    [Fact]
    public async Task Choices_are_recorded_by_name()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (_, teacher) = await ClassSetup.TeacherAsync(factory);
        (await admin.PostAsJsonAsync($"/api/v1/admin/users/{teacher.Id}/suspend", new { reason = "Asked to pause" }, Ct)).EnsureSuccessStatusCode();
        var entry = (await Ok(admin.GetAsync($"{Log}?targetType=User&targetId={teacher.Id}&action=users.suspend", Ct))).GetProperty("data")[0];
        entry.GetProperty("targetName").GetString().ShouldBe(teacher.DisplayName);
        entry.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("field").GetString() == "status").GetProperty("after").GetString().ShouldBe("Suspended");
    }

    // ---------------------------------------------------------------- one record's history

    [Fact]
    public async Task A_teachers_history_holds_their_application_documents_and_standing_and_their_account_for_those_who_may_see_it()
    {
        var (_, teacher) = await ClassSetup.TeacherAsync(factory);
        var (_, other) = await ClassSetup.TeacherAsync(factory);
        var now = factory.Time.GetUtcNow();
        var application = Guid.CreateVersion7();
        var document = Guid.CreateVersion7();
        await SqlAsync($"""
            INSERT INTO people.teacher_applications (id, teacher_user_id, status, started_at, submissions, checks, created_at, updated_at)
            VALUES ({application}, {teacher.Id}, 'Approved', {now}, 1, ARRAY[]::text[], {now}, {now})
            """);
        await SqlAsync($"""
            INSERT INTO people.teacher_documents (id, application_id, teacher_user_id, type, storage_key, content_type, size_bytes, sha256, original_name, uploaded_at, status, created_at, updated_at)
            VALUES ({document}, {application}, {teacher.Id}, 'NationalId', {$"t/{document}"}, 'application/pdf', 1, 'x', 'id.pdf', {now}, 'Pending', {now}, {now})
            """);
        await EntryAsync("teachers.application_decide", null, "TeacherApplication", application.ToString(), now.AddMinutes(-4));
        await EntryAsync("teachers.document_review", null, "TeacherDocument", document.ToString(), now.AddMinutes(-3));
        await EntryAsync("teachers.standing_change", null, "Teacher", teacher.Id.ToString(), now.AddMinutes(-2));
        await EntryAsync("users.suspend", null, "User", teacher.Id.ToString(), now.AddMinutes(-1));
        await EntryAsync("teachers.standing_change", null, "Teacher", other.Id.ToString(), now);

        var path = $"/api/v1/admin/teachers/{teacher.Id}/audit";
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        (await ActionsAsync(reviewer, path)).ShouldBe(["teachers.standing_change", "teachers.document_review", "teachers.application_decide"]);
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        (await ActionsAsync(admin, path)).ShouldBe(["users.suspend", "teachers.standing_change", "teachers.document_review", "teachers.application_decide"]);
        var (_, learner) = await factory.SignInAsAsync(Roles.Learner);
        (await reviewer.GetAsync($"/api/v1/admin/teachers/{learner.Id}/audit", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_payments_history_holds_its_order_and_the_orders_other_payments()
    {
        var (finance, user) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var now = factory.Time.GetUtcNow();
        var (order, first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await SqlAsync($"""
            INSERT INTO commerce.orders (id, invoice_number, payer_id, for_user_id, status, total, currency, issued_at, due_at, amount_paid, amount_refunded, items, created_at, updated_at)
            VALUES ({order}, nextval('commerce.invoice_numbers'), {user.Id}, {user.Id}, 'Cancelled', 100, 'KES', {now}, {now}, 0, 0, '[]', {now}, {now})
            """);
        foreach (var payment in new[] { first, second })
        {
            await SqlAsync($"""
                INSERT INTO commerce.payment_submissions (id, order_id, submitted_by, code, amount, phone, paid_at, status, submitted_at, decided_at, created_at, updated_at)
                VALUES ({payment}, {order}, {user.Id}, {$"H{payment:N}"[^10..].ToUpperInvariant()}, 100, '+254712345678', {now}, 'Rejected', {now}, {now}, {now}, {now})
                """);
        }

        await EntryAsync("orders.place", user.Id, "Order", order.ToString(), now.AddMinutes(-4));
        await EntryAsync("payments.reject", user.Id, "PaymentSubmission", first.ToString(), now.AddMinutes(-3));
        await EntryAsync("payments.confirm", user.Id, "PaymentSubmission", second.ToString(), now.AddMinutes(-2));
        await EntryAsync("refunds.record", user.Id, "Order", order.ToString(), now.AddMinutes(-1));

        (await ActionsAsync(finance, $"/api/v1/admin/payments/{first}/audit")).ShouldBe(["refunds.record", "payments.confirm", "payments.reject", "orders.place"]);
        (await finance.GetAsync($"/api/v1/admin/payments/{Guid.NewGuid()}/audit", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_resources_history_is_written_as_it_is_worked_on()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var created = await manager.PostAsJsonAsync("/api/v1/admin/resources", new { type = "Notes", title = "Fractions" }, Ct);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetGuid();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var entry = (await Ok(reviewer.GetAsync($"/api/v1/admin/resources/{id}/audit", Ct))).GetProperty("data").EnumerateArray().Single();
        (entry.GetProperty("action").GetString(), entry.GetProperty("targetName").GetString()).ShouldBe(("content.resource_create", "Fractions"));
        (await reviewer.GetAsync($"/api/v1/admin/resources/{Guid.NewGuid()}/audit", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------- the clean-up

    private Task<IReadOnlyDictionary<string, int>?> RunAsync() => factory.Services.GetRequiredService<RetentionCleaner>().RunIfDueAsync(Ct);

    [Fact]
    public async Task The_clean_up_is_off_until_a_super_admin_turns_it_on_and_then_removes_only_what_is_old_and_finished()
    {
        var (super, owner) = await factory.SignInAsAsync(Roles.SuperAdmin);
        var now = factory.Time.GetUtcNow();
        var person = owner.Id;

        async Task<Guid> EventAsync(int days)
        {
            var e = SecurityEvent.Create(SecurityEventTypes.SignInSucceeded, person, now.AddDays(-days), null, null);
            await InDb(db => { db.Add(e); return db.SaveChangesAsync(Ct); });
            return e.Id;
        }

        async Task<Guid> SessionAsync(int startedDaysAgo, bool rotated)
        {
            var s = Session.Start(person, $"{Guid.NewGuid():N}{Guid.NewGuid():N}", now.AddDays(-startedDaysAgo), null, null);
            if (rotated)
            {
                s.Rotate($"{Guid.NewGuid():N}{Guid.NewGuid():N}", now.AddDays(-startedDaysAgo).AddHours(1), null);
            }

            await InDb(db => { db.Add(s); return db.SaveChangesAsync(Ct); });
            return s.Id;
        }

        async Task<Guid> MessageAsync(int days, bool delivered)
        {
            var id = Guid.CreateVersion7();
            var at = now.AddDays(-days);
            await SqlAsync($"INSERT INTO outbox.messages (id, type, payload, occurred_at, processed_at, attempts) VALUES ({id}, 'x', '[]', {at}, {(delivered ? at : null)}, 0)");
            return id;
        }

        var (oldEvent, newEvent) = (await EventAsync(731), await EventAsync(729));
        var (oldSession, newSession) = (await SessionAsync(98, rotated: true), await SessionAsync(90, rotated: false));
        var (oldMessage, newMessage, stuck) = (await MessageAsync(31, true), await MessageAsync(29, true), await MessageAsync(400, false));
        await EntryAsync("payments.confirm", person, "Order", "keep", now.AddYears(-12));

        var off = await Ok(super.GetAsync(Retention, Ct));
        (off.GetProperty("enabled").GetBoolean(), off.GetProperty("nextRunAt").ValueKind, off.GetProperty("lastRun").ValueKind)
            .ShouldBe((false, JsonValueKind.Null, JsonValueKind.Null));
        off.GetProperty("rules").EnumerateArray().ShouldAllBe(r => r.GetProperty("days").GetInt32() > 0);
        off.GetProperty("rules").EnumerateArray().Single(r => r.GetProperty("key").GetString() == "messages").GetProperty("oldEnough").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        (await RunAsync()).ShouldBeNull("it is off");

        var on = await Ok(super.PutAsJsonAsync(Retention, new { enabled = true }, Ct));
        (on.GetProperty("enabled").GetBoolean(), on.GetProperty("nextRunAt").GetDateTimeOffset() > now).ShouldBe((true, true));
        (await RunAsync()).ShouldBeNull("it waits for the next night");

        await SqlAsync($"UPDATE admin.system_settings SET changed_at = {now.AddDays(-2)} WHERE key = 'retention.enabled'");
        var removed = (await RunAsync()).ShouldNotBeNull();
        removed.Keys.ShouldBe(["securityEvents", "notices", "signIns", "messages"], ignoreOrder: true);
        (await RunAsync()).ShouldBeNull("once a night");

        (await InDb(db => db.Set<SecurityEvent>().Where(e => e.Id == oldEvent || e.Id == newEvent).Select(e => e.Id).ToListAsync(Ct))).ShouldBe([newEvent]);
        (await InDb(db => db.Set<Session>().Where(s => s.Id == oldSession || s.Id == newSession).Select(s => s.Id).ToListAsync(Ct))).ShouldBe([newSession]);
        (await InDb(db => db.OutboxMessages.Where(m => m.Id == oldMessage || m.Id == newMessage || m.Id == stuck).Select(m => m.Id).ToListAsync(Ct)))
            .ShouldBe([newMessage, stuck], ignoreOrder: true, "an undelivered message is never removed");
        (await InDb(db => db.AuditEntries.CountAsync(e => e.TargetId == "keep", Ct))).ShouldBe(1, "the audit trail is kept for good");

        var after = await Ok(super.GetAsync(Retention, Ct));
        after.GetProperty("lastRun").GetProperty("removed").GetProperty("messages").GetInt32().ShouldBe(removed["messages"]);
        (await ActionsAsync(super, $"{Log}?targetId=retention.enabled&action=retention.set&actorId={person}")).ShouldBe(["retention.set"]);
        (await super.PutAsJsonAsync("/api/v1/admin/settings/retention.enabled", new { value = 1 }, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.NotFound, "an Admin can't turn it on through the settings");
        (await Ok(super.PutAsJsonAsync(Retention, new { enabled = false }, Ct))).GetProperty("enabled").GetBoolean().ShouldBeFalse();
    }
}
