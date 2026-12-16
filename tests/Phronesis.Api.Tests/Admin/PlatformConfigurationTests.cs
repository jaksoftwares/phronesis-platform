using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Classes;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Notifications;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Testing;

namespace Phronesis.Api.Tests.Admin;

/// <summary>Administration (P10.1): settings, the organisation profile, maintenance mode and notice wording.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class PlatformConfigurationTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Settings = "/api/v1/admin/settings";
    private const string Organisation = "/api/v1/admin/organisation";
    private const string Maintenance = "/api/v1/admin/maintenance";
    private const string Templates = "/api/v1/admin/notification-templates";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ClassSetup.ReleaseAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database.ExecuteSqlRawAsync("UPDATE admin.feature_flags SET enabled = true", Ct);
        }

        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        await ClearAsync();
    }

    /// <summary>The database is shared: leaving it closed or reworded would break other tests.</summary>
    public ValueTask DisposeAsync() => new(ClearAsync());

    private async Task ClearAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database.ExecuteSqlRawAsync(
            "DELETE FROM admin.system_settings; DELETE FROM admin.organisation_profile; DELETE FROM admin.maintenance_mode; DELETE FROM comms.notice_wordings;");
        factory.Services.GetRequiredService<IPlatformConfiguration>().Invalidate();
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<string> Invalid(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty(field)[0].GetString()!;
    }

    private async Task<JsonElement> LastAuditAsync(string action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var entry = await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().AuditEntries
            .Where(e => e.Action == action && e.TargetId != null).OrderByDescending(e => e.Id).FirstAsync(Ct);
        return JsonDocument.Parse($$"""{"before":{{entry.Before ?? "null"}},"after":{{entry.After ?? "null"}}}""").RootElement.Clone();
    }

    // ---------------------------------------------------------------- settings

    [Fact]
    public async Task A_setting_takes_effect_at_once_is_audited_and_can_be_put_back()
    {
        var (admin, user) = await factory.SignInAsAsync(Roles.Admin);
        var all = (await Ok(await admin.GetAsync(Settings, Ct))).EnumerateArray().ToList();
        all.Count.ShouldBe(SystemSettings.All.Count);
        all.ShouldAllBe(s => s.GetProperty("isDefault").GetBoolean() && s.GetProperty("value").GetInt32() == s.GetProperty("default").GetInt32());

        var set = await Ok(await admin.PutAsJsonAsync($"{Settings}/support.open_requests", new { value = 1 }, Ct));
        (set.GetProperty("value").GetInt32(), set.GetProperty("isDefault").GetBoolean(), set.GetProperty("changedBy").GetGuid()).ShouldBe((1, false, user.Id));
        var audit = await LastAuditAsync("admin.settings.set");
        audit.GetProperty("before").GetProperty("value").ValueKind.ShouldBe(JsonValueKind.Null);
        audit.GetProperty("after").GetProperty("value").GetInt32().ShouldBe(1);

        var platform = factory.Services.GetRequiredService<IPlatformConfiguration>();
        (await platform.SettingAsync(SystemSettings.OpenSupportRequests, Ct)).ShouldBe(1);
        (await platform.SettingAsync(SystemSettings.InvoiceDays, Ct)).ShouldBe(3, "others keep their default");

        var reset = await Ok(await admin.DeleteAsync($"{Settings}/support.open_requests", Ct));
        (reset.GetProperty("value").GetInt32(), reset.GetProperty("isDefault").GetBoolean()).ShouldBe((10, true));
        (await platform.SettingAsync(SystemSettings.OpenSupportRequests, Ct)).ShouldBe(10);
    }

    [Fact]
    public async Task A_limit_set_by_staff_is_the_one_people_meet()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        await Ok(await admin.PutAsJsonAsync($"{Settings}/family.open_invitations", new { value = 1 }, Ct));

        var family = await ClassSetup.FamilyAsync(factory);
        Task<HttpResponseMessage> Invite() => family.Learner.PostAsJsonAsync(
            "/api/v1/me/guardians/invitations", new { email = $"{Guid.NewGuid():N}@example.com" }, Ct);
        var first = await Invite();
        first.StatusCode.ShouldBe(HttpStatusCode.Accepted, await first.Content.ReadAsStringAsync(Ct));
        var refused = await Invite();
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(Ct)).ShouldContain("You have 1 invitation waiting");
    }

    [Fact]
    public async Task Settings_outside_their_limits_and_unknown_ones_are_refused()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        (await Invalid(await admin.PutAsJsonAsync($"{Settings}/payments.invoice_days", new { value = 31 }, Ct), "value"))
            .ShouldBe("Enter a whole number from 1 to 30.");
        (await admin.PutAsJsonAsync($"{Settings}/payments.invoice_days", new { value = 2.5 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"{Settings}/payments.paybill", new { value = 1 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------- organisation

    [Fact]
    public async Task The_organisation_profile_is_cleaned_up_public_in_part_and_audited()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        (await Ok(await factory.CreateClient().GetAsync("/api/v1/organisation", Ct))).GetProperty("name").GetString().ShouldBe("Phronesis Homeschool");

        var saved = await Ok(await admin.PutAsJsonAsync(Organisation, new
        {
            name = "  Phronesis   Academy ", legalName = "Phronesis Learning Ltd", kraPin = "p051234567x", email = "hello@example.com", phone = "0712 345 678",
            address = "Ngong Road,\nNairobi",
        }, Ct));
        saved.GetProperty("name").GetString().ShouldBe("Phronesis Academy");
        saved.GetProperty("kraPin").GetString().ShouldBe("P051234567X");
        saved.GetProperty("phone").GetString().ShouldBe("+254712345678");
        saved.GetProperty("address").GetString().ShouldBe("Ngong Road, Nairobi");

        var contact = await Ok(await factory.CreateClient().GetAsync("/api/v1/organisation", Ct));
        contact.EnumerateObject().Select(p => p.Name).ShouldBe(["name", "email", "phone", "address"], "tax and registration details are only on invoices");
        contact.GetProperty("name").GetString().ShouldBe("Phronesis Academy");

        var audit = await LastAuditAsync("admin.organisation.set");
        audit.GetProperty("before").GetProperty("name").GetString().ShouldBe("Phronesis Homeschool");
        audit.GetProperty("after").GetProperty("taxNumber").GetString().ShouldBe("P051234567X");
    }

    [Fact]
    public async Task Organisation_details_are_checked()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        (await Invalid(await admin.PutAsJsonAsync(Organisation, new { name = " " }, Ct), "name")).ShouldContain("Enter the name");
        (await Invalid(await admin.PutAsJsonAsync(Organisation, new { name = "Phronesis", kraPin = "12345" }, Ct), "kraPin")).ShouldContain("KRA PIN");
        (await Invalid(await admin.PutAsJsonAsync(Organisation, new { name = "Phronesis", email = "nowhere" }, Ct), "email")).ShouldContain("valid email");
        (await Invalid(await admin.PutAsJsonAsync(Organisation, new { name = "Phronesis", phone = "12" }, Ct), "phone")).ShouldContain("Kenyan");
    }

    // ---------------------------------------------------------------- maintenance

    [Fact]
    public async Task Maintenance_closes_the_platform_to_everyone_but_the_people_running_it()
    {
        var (super, _) = await factory.SignInAsAsync(Roles.SuperAdmin);
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var anyone = factory.CreateClient();
        (await Ok(await anyone.GetAsync("/api/v1/maintenance", Ct))).GetProperty("active").GetBoolean().ShouldBeFalse();

        await Ok(await super.PutAsJsonAsync(Maintenance, new { active = true, message = "We're moving to a bigger server.", expectedEnd = DateTimeOffset.UtcNow.AddHours(1) }, Ct));

        foreach (var (who, path) in new[] { (learner, "/api/v1/me/notifications"), (admin, Settings), (anyone, "/api/v1/plans"), (anyone, "/api/v1/me/notifications") })
        {
            var refused = await who.GetAsync(path, Ct);
            refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, path);
            refused.Headers.RetryAfter!.Delta!.Value.ShouldBeInRange(TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
            (problem.GetProperty("code").GetString(), problem.GetProperty("detail").GetString())
                .ShouldBe(("platform.maintenance", "We're moving to a bigger server."));
        }

        // What the web app needs to say so, signing in, and health checks still answer.
        (await Ok(await anyone.GetAsync("/api/v1/maintenance", Ct))).GetProperty("message").GetString().ShouldBe("We're moving to a bigger server.");
        (await anyone.GetAsync("/api/v1/features", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anyone.GetAsync("/api/v1/organisation", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await learner.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anyone.PostAsJsonAsync("/api/v1/auth/sign-in", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await anyone.GetAsync("/health/live", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Super Admin carries on, and opens it again.
        await Ok(await super.GetAsync(Settings, Ct));
        var opened = await Ok(await super.PutAsJsonAsync(Maintenance, new { active = false }, Ct));
        opened.GetProperty("message").ValueKind.ShouldBe(JsonValueKind.Null);
        await Ok(await learner.GetAsync("/api/v1/me/notifications", Ct));

        var audit = await LastAuditAsync("admin.maintenance.set");
        (audit.GetProperty("before").GetProperty("active").GetBoolean(), audit.GetProperty("after").GetProperty("active").GetBoolean()).ShouldBe((true, false));
    }

    [Fact]
    public async Task Closing_needs_a_message_and_a_sensible_end_and_a_super_admin()
    {
        var (super, _) = await factory.SignInAsAsync(Roles.SuperAdmin);
        (await Invalid(await super.PutAsJsonAsync(Maintenance, new { active = true, message = "" }, Ct), "message")).ShouldContain("Say what people should be told");
        (await Invalid(await super.PutAsJsonAsync(Maintenance, new { active = true, message = "Back soon.", expectedEnd = DateTimeOffset.UtcNow.AddHours(-1) }, Ct), "expectedEnd"))
            .ShouldContain("next 7 days");
        (await Ok(await factory.CreateClient().GetAsync("/api/v1/maintenance", Ct))).GetProperty("active").GetBoolean().ShouldBeFalse();

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        (await admin.PutAsJsonAsync(Maintenance, new { active = true, message = "Closed." }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // ---------------------------------------------------------------- wording

    [Fact]
    public async Task Staff_wording_reaches_the_inbox_and_the_email_until_it_is_reset()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        await Ok(await admin.PutAsJsonAsync($"{Templates}/family.link_started", new
        {
            title = "{person} joined you on Phronesis", message = "{person} can now follow your learning.", email = "Good news: {person} can now follow your learning.",
        }, Ct));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var text = (await scope.ServiceProvider.GetRequiredService<IPlatformConfiguration>().WordingsAsync(Ct))
                .Of(NoticeTemplates.LinkStartedForLearner, ("person", "Brian {person} Kamau"));
            (text.Title, text.Message, text.Email).ShouldBe((
                "Brian {person} Kamau joined you on Phronesis", "Brian {person} Kamau can now follow your learning.",
                "Good news: Brian {person} Kamau can now follow your learning."), "values are never filled in again");
        }

        var listed = (await Ok(await admin.GetAsync($"{Templates}?topic=Family", Ct))).EnumerateArray().ToList();
        listed.Count.ShouldBe(4);
        var own = listed.Single(t => t.GetProperty("code").GetString() == "family.link_started");
        own.GetProperty("isBuiltIn").GetBoolean().ShouldBeFalse();
        own.GetProperty("builtIn").GetProperty("title").GetString().ShouldBe("You're now linked to {person}");
        own.GetProperty("placeholders")[0].GetProperty("name").GetString().ShouldBe("person");

        var reset = await Ok(await admin.DeleteAsync($"{Templates}/family.link_started", Ct));
        reset.GetProperty("isBuiltIn").GetBoolean().ShouldBeTrue();
        reset.GetProperty("words").GetProperty("title").GetString().ShouldBe("You're now linked to {person}");
    }

    [Fact]
    public async Task An_event_is_told_in_staff_wording()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        await Ok(await admin.PutAsJsonAsync($"{Templates}/support.ticket_received",
            new { title = "Got it: {reference}", message = "We have “{subject}”.", email = "We have “{subject}” and will write back today." }, Ct));

        var (learner, user) = await factory.SignInAsAsync(Roles.Learner);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Technical"), "category" }, { new StringContent("Can't open my notes"), "subject" }, { new StringContent("The page stays blank."), "body" },
        };
        (await learner.PostAsync("/api/v1/me/support-tickets", form, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        await factory.DispatchOutboxAsync();

        var notice = (await Ok(await learner.GetAsync("/api/v1/me/notifications", Ct))).GetProperty("data").EnumerateArray().Single();
        notice.GetProperty("title").GetString()!.ShouldStartWith("Got it: ");
        notice.GetProperty("message").GetString().ShouldBe("We have “Can't open my notes”.");
        var email = factory.Emails.To(user.Email).ShouldHaveSingleItem();
        email.Subject.ShouldStartWith("Got it: ");
        email.TextBody.ShouldContain("We have “Can't open my notes” and will write back today.");
    }

    [Fact]
    public async Task Wording_is_checked_and_can_be_previewed_before_saving()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        const string refund = $"{Templates}/payments.refund_recorded";
        var preview = await Ok(await admin.PostAsJsonAsync($"{refund}/preview", new { title = "Refund\nfor {reference}", message = "{amount} is on its way." }, Ct));
        (preview.GetProperty("title").GetString(), preview.GetProperty("message").GetString(), preview.GetProperty("email").GetString())
            .ShouldBe(("Refund for PHX-10023", "KES 1,500 is on its way.", "KES 1,500 is on its way."));

        (await Invalid(await admin.PutAsJsonAsync(refund, new { title = "Refund", message = "Dear {learner}" }, Ct), "message")).ShouldContain("can't fill in {learner}. Use {reference}");
        (await Invalid(await admin.PutAsJsonAsync(refund, new { title = "Refund {reference", message = "Sent." }, Ct), "title")).ShouldContain("Curly brackets");
        (await Invalid(await admin.PutAsJsonAsync(refund, new { title = "", message = "Sent." }, Ct), "title")).ShouldContain("Write what it should say");
        (await Invalid(await admin.PostAsJsonAsync($"{refund}/preview", new { title = "Refund", message = new string('a', 601) }, Ct), "message")).ShouldContain("at most 600");
        (await admin.PutAsJsonAsync($"{Templates}/identity.password_reset", new { title = "x", message = "y" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await Ok(await admin.GetAsync(Templates, Ct))).EnumerateArray().ShouldAllBe(t => t.GetProperty("isBuiltIn").GetBoolean(), "nothing was saved");
    }
}
