using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Support;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Support;

/// <summary>The help desk (P9.3): requests, conversation, internal notes, assignment, targets, escalation, resolution and rating.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class SupportTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/support-tickets";
    private const string Desk = "/api/v1/admin/support-tickets";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[64]];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key IN ('support', 'messaging')", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
    }

    private static MultipartFormDataContent Form(IReadOnlyDictionary<string, string> fields, bool withScreenshot = false)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        if (withScreenshot)
        {
            form.Add(new ByteArrayContent(Png), "files", "screenshot.png");
        }

        return form;
    }

    private static async Task<JsonElement> SubmitAsync(HttpClient client, string subject, string category = "Payments", bool withScreenshot = false)
    {
        using var form = Form(new Dictionary<string, string>
        {
            ["category"] = category,
            ["subject"] = subject,
            ["body"] = "I paid on M-PESA yesterday but my plan isn't active.",
            ["pagePath"] = "/account/orders",
        }, withScreenshot);
        return await Ok(await client.PostAsync(Mine, form, Ct));
    }

    private async Task RunTimersAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<ICommandHandler<RunSupportTimers, int>>().Handle(new RunSupportTimers(), Ct)).IsSuccess.ShouldBeTrue();
    }

    private async Task SqlAsync(FormattableString sql)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database.ExecuteSqlAsync(sql, Ct);
    }

    [Fact]
    public async Task A_request_goes_back_and_forth_with_private_internal_notes_then_is_resolved_and_rated()
    {
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (stranger, _) = await factory.SignInAsAsync(Roles.Learner);
        var (agent, agentUser) = await factory.SignInAsAsync(Roles.SupportAgent);

        var subject = $"Plan not active {Guid.NewGuid():N}";
        var mine = await SubmitAsync(learner, subject, withScreenshot: true);
        var id = mine.GetProperty("id").GetGuid();
        var reference = mine.GetProperty("reference").GetString()!;
        reference.ShouldMatch(@"^T-\d{5,}$");
        (mine.GetProperty("status").GetString(), mine.GetProperty("pagePath").GetString()).ShouldBe(("New", "/account/orders"));
        var screenshot = mine.GetProperty("messages")[0].GetProperty("attachments")[0];
        screenshot.GetProperty("contentType").GetString().ShouldBe("image/png");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(learnerUser.Email).ShouldContain(m => m.Subject == $"We've received your request {reference}");
        factory.Emails.To(agentUser.Email).ShouldContain(m => m.Subject == $"New support request {reference}: {subject}");

        // Private to the requester and the help desk.
        (await stranger.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await learner.GetAsync($"{Desk}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var queue = await Ok(await agent.GetAsync($"{Desk}?search={reference}", Ct));
        var row = queue.GetProperty("data").EnumerateArray().ShouldHaveSingleItem();
        (row.GetProperty("priority").GetString(), row.GetProperty("status").GetString()).ShouldBe(("High", "New"), "payment problems start high");

        // An internal note stays with the help desk, with its file.
        using (var note = Form(new Dictionary<string, string> { ["body"] = "Checked the statement: payment arrived late.", ["internal"] = "true" }, withScreenshot: true))
        {
            var withNote = await Ok(await agent.PostAsync($"{Desk}/{id}/messages", note, Ct));
            withNote.GetProperty("status").GetString().ShouldBe("New", "a note isn't an answer");
            var noteFile = withNote.GetProperty("messages")[1].GetProperty("attachments")[0].GetProperty("id").GetGuid();
            (await learner.GetAsync($"{Mine}/{id}/attachments/{noteFile}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await agent.GetAsync($"{Desk}/{id}/attachments/{noteFile}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await Ok(await learner.GetAsync($"{Mine}/{id}", Ct))).GetProperty("messages").GetArrayLength().ShouldBe(1);

        using (var reply = Form(new Dictionary<string, string> { ["body"] = "Thanks, we've activated your plan. Please check now." }))
        {
            var answered = await Ok(await agent.PostAsync($"{Desk}/{id}/messages", reply, Ct));
            (answered.GetProperty("status").GetString(), answered.GetProperty("assigneeUserId").GetGuid()).ShouldBe(("WaitingOnRequester", agentUser.Id));
            answered.GetProperty("firstRespondedAt").ValueKind.ShouldBe(JsonValueKind.String);
        }

        await factory.DispatchOutboxAsync();
        factory.Emails.To(learnerUser.Email).ShouldContain(m => m.Subject == $"Reply on your request {reference}");
        var seen = await Ok(await learner.GetAsync($"{Mine}/{id}", Ct));
        seen.GetProperty("messages").GetArrayLength().ShouldBe(2);
        seen.GetProperty("messages")[1].GetProperty("byStaff").GetBoolean().ShouldBeTrue();
        (await learner.GetAsync($"{Mine}/{id}/attachments/{screenshot.GetProperty("id").GetGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using (var back = Form(new Dictionary<string, string> { ["body"] = "It works now, thank you!" }))
        {
            (await Ok(await learner.PostAsync($"{Mine}/{id}/messages", back, Ct))).GetProperty("status").GetString().ShouldBe("Open");
        }

        await factory.DispatchOutboxAsync();
        factory.Emails.To(agentUser.Email).ShouldContain(m => m.Subject.StartsWith($"{reference}: ", StringComparison.Ordinal) && m.Subject.EndsWith(" replied", StringComparison.Ordinal));

        (await learner.PostAsJsonAsync($"{Mine}/{id}/rating", new { rating = 5 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict, "rate once resolved");
        (await Ok(await agent.PostAsync($"{Desk}/{id}/resolve", null, Ct))).GetProperty("status").GetString().ShouldBe("Resolved");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(learnerUser.Email).ShouldContain(m => m.Subject == $"Your request {reference} is resolved");

        var rated = await Ok(await learner.PostAsJsonAsync($"{Mine}/{id}/rating", new { rating = 5, comment = "Quick and kind." }, Ct));
        (rated.GetProperty("rating").GetInt32(), rated.GetProperty("canRate").GetBoolean()).ShouldBe((5, false));
        (await learner.PostAsJsonAsync($"{Mine}/{id}/rating", new { rating = 1 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Ok(await agent.GetAsync($"{Desk}/{id}", Ct))).GetProperty("rating").GetInt32().ShouldBe(5);
    }

    [Fact]
    public async Task A_request_nobody_answers_in_time_is_escalated_and_a_quiet_resolved_one_closes()
    {
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var (agent, _) = await factory.SignInAsAsync(Roles.SupportAgent);
        var (_, adminUser) = await factory.SignInAsAsync(Roles.Admin);

        var id = (await SubmitAsync(learner, "Can't join my class", "Classes")).GetProperty("id").GetGuid();
        await RunTimersAsync();
        (await Ok(await agent.GetAsync($"{Desk}/{id}", Ct))).GetProperty("escalated").GetBoolean().ShouldBeFalse();

        await SqlAsync($"UPDATE support.tickets SET first_response_due = {factory.Time.GetUtcNow().AddMinutes(-1)} WHERE id = {id}");
        var overdue = await Ok(await agent.GetAsync($"{Desk}?overdue=true", Ct));
        overdue.GetProperty("data").EnumerateArray().ShouldContain(t => t.GetProperty("id").GetGuid() == id && t.GetProperty("responseOverdue").GetBoolean());

        await RunTimersAsync();
        await factory.DispatchOutboxAsync();
        var escalated = await Ok(await agent.GetAsync($"{Desk}/{id}", Ct));
        escalated.GetProperty("escalated").GetBoolean().ShouldBeTrue();
        escalated.GetProperty("escalationReason").GetString()!.ShouldStartWith("No reply within the normal-priority");
        factory.Emails.To(adminUser.Email).ShouldContain(m => m.Subject.StartsWith("Escalated: ", StringComparison.Ordinal) && m.Subject.Contains("Can't join my class", StringComparison.Ordinal));
        (await agent.PostAsJsonAsync($"{Desk}/{id}/escalate", new { reason = "Again" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        await Ok(await agent.PostAsync($"{Desk}/{id}/resolve", null, Ct));
        await RunTimersAsync();
        (await Ok(await learner.GetAsync($"{Mine}/{id}", Ct))).GetProperty("status").GetString().ShouldBe("Resolved", "still inside the reopen window");

        await SqlAsync($"UPDATE support.tickets SET resolved_at = {factory.Time.GetUtcNow().AddDays(-8)} WHERE id = {id}");
        await RunTimersAsync();
        var closed = await Ok(await learner.GetAsync($"{Mine}/{id}", Ct));
        (closed.GetProperty("status").GetString(), closed.GetProperty("canReply").GetBoolean(), closed.GetProperty("canRate").GetBoolean()).ShouldBe(("Closed", false, true));
        using var late = Form(new Dictionary<string, string> { ["body"] = "Still broken" });
        (await learner.PostAsync($"{Mine}/{id}/messages", late, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Requests_are_assigned_to_the_help_desk_triaged_and_checked()
    {
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var (agent, agentUser) = await factory.SignInAsAsync(Roles.SupportAgent);
        var (colleague, colleagueUser) = await factory.SignInAsAsync(Roles.SupportAgent);
        var (_, teacherUser) = await factory.SignInAsAsync(Roles.Teacher);

        var created = await SubmitAsync(learner, "Where is my receipt?", "Other");
        var id = created.GetProperty("id").GetGuid();

        (await Ok(await agent.GetAsync($"{Desk}/agents", Ct))).EnumerateArray().Select(a => a.GetProperty("id").GetGuid()).ShouldContain(colleagueUser.Id);
        (await agent.PostAsJsonAsync($"{Desk}/{id}/assign", new { assigneeUserId = teacherUser.Id }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var assigned = await Ok(await agent.PostAsJsonAsync($"{Desk}/{id}/assign", new { assigneeUserId = colleagueUser.Id }, Ct));
        (assigned.GetProperty("status").GetString(), assigned.GetProperty("assigneeName").GetString()).ShouldBe(("Open", colleagueUser.DisplayName));
        await factory.DispatchOutboxAsync();
        (await Ok(await colleague.GetAsync("/api/v1/me/notifications", Ct))).GetProperty("data").EnumerateArray()
            .Select(n => n.GetProperty("event").GetString()).ShouldContain("support.assigned");
        factory.Emails.To(colleagueUser.Email).ShouldContain(m => m.Subject == $"{created.GetProperty("reference").GetString()} assigned to you");
        (await Ok(await agent.GetAsync($"{Desk}?assignee={colleagueUser.Id}", Ct))).GetProperty("data").EnumerateArray()
            .ShouldContain(t => t.GetProperty("id").GetGuid() == id);
        (await Ok(await agent.GetAsync($"{Desk}?assignee=none", Ct))).GetProperty("data").EnumerateArray()
            .ShouldNotContain(t => t.GetProperty("id").GetGuid() == id);

        var normal = await Ok(await agent.GetAsync($"{Desk}/{id}", Ct));
        var urgent = await Ok(await agent.PutAsJsonAsync($"{Desk}/{id}/triage", new { category = "Payments", priority = "Urgent" }, Ct));
        (urgent.GetProperty("category").GetString(), urgent.GetProperty("priority").GetString()).ShouldBe(("Payments", "Urgent"));
        urgent.GetProperty("firstResponseDue").GetDateTimeOffset().ShouldBeLessThan(normal.GetProperty("firstResponseDue").GetDateTimeOffset());

        // Checks on what people send.
        using (var empty = Form(new Dictionary<string, string> { ["category"] = "Other", ["subject"] = "", ["body"] = "" }))
        {
            (await learner.PostAsync(Mine, empty, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        using (var fake = Form(new Dictionary<string, string> { ["category"] = "Other", ["subject"] = "Help", ["body"] = "See file" }))
        {
            fake.Add(new ByteArrayContent("not really a picture"u8.ToArray()), "files", "photo.png");
            (await learner.PostAsync(Mine, fake, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await learner.PostAsJsonAsync($"{Mine}/{id}/close", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Ok(await learner.GetAsync(Mine, Ct))).GetProperty("data").EnumerateArray()
            .Single(t => t.GetProperty("id").GetGuid() == id).GetProperty("status").GetString().ShouldBe("Closed");
        _ = agentUser;
    }
}
