using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Identity;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Testing.Builders;

namespace Phronesis.Api.Tests.Identity;

/// <summary>The account area: profile, email address, devices and agreements.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AccountTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Password = "my long account password";
    private const string WindowsChrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string AndroidChrome = "Mozilla/5.0 (Linux; Android 13; TECNO KI5q) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Mobile Safari/537.36";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- arrange ----

    private static string NewEmail(string who = "achieng") => $"{who}-{Guid.NewGuid():N}@example.co.ke";

    private async Task<User> Account(string? email = null)
    {
        var user = A.User().WithEmail(email ?? NewEmail()).WithDisplayName("Achieng Odhiambo").Build();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        db.Add(user);
        db.Add(PasswordCredential.Create(user.Id, scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(Password), factory.Time.GetUtcNow()));
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private Task<List<string>> EventsFor(Guid userId) =>
        InDb(db => db.Set<SecurityEvent>().Where(e => e.UserId == userId).Select(e => e.Type).ToListAsync(Ct));

    private async Task<HttpClient> SignedIn(string email, string userAgent = WindowsChrome, string password = Password)
    {
        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
        var response = await anonymous.PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString());
        return client;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> FieldError(HttpResponseMessage response, string field) =>
        (await Body(response)).GetProperty("errors").GetProperty(field)[0].GetString()!;

    private static Task<HttpResponseMessage> ChangeEmail(HttpClient client, string newEmail, string currentPassword = Password) =>
        client.PostAsJsonAsync("/api/v1/me/email", new { newEmail, currentPassword }, Ct);

    private Task<HttpResponseMessage> Confirm(string token) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/email/confirm", new { token }, Ct);

    private Task<HttpResponseMessage> Undo(string token) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/email/undo", new { token }, Ct);

    private async Task<string> TokenFrom(string to, string subject)
    {
        await factory.DispatchOutboxAsync();
        var message = factory.Emails.To(to).Last(m => m.Subject == subject);
        return Uri.UnescapeDataString(CapturedEmails.LinkIn(message).Query.Split('=', 2)[1]);
    }

    private async Task<HttpStatusCode> SignInStatus(string email, string password = Password) =>
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password }, Ct)).StatusCode;

    // ---- profile ----

    [Fact]
    public async Task Changing_the_name_shows_straight_away()
    {
        var user = await Account();
        var client = await SignedIn(user.Email);

        var response = await client.PatchAsJsonAsync("/api/v1/me/profile", new { displayName = "  Achieng W. Odhiambo " }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(response)).GetProperty("displayName").GetString().ShouldBe("Achieng W. Odhiambo");
        var me = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct);
        me.GetProperty("user").GetProperty("displayName").GetString().ShouldBe("Achieng W. Odhiambo");

        var blank = await client.PatchAsJsonAsync("/api/v1/me/profile", new { displayName = "   " }, Ct);
        blank.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await FieldError(blank, "displayName")).ShouldBe("Enter your name.");
    }

    // ---- email address ----

    [Fact]
    public async Task Changing_email_takes_effect_only_once_the_new_address_is_confirmed()
    {
        var user = await Account();
        var client = await SignedIn(user.Email);
        var next = NewEmail("achieng-new");

        var asked = await ChangeEmail(client, next);
        asked.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Body(asked)).GetProperty("email").GetString().ShouldBe(next);
        (await SignInStatus(user.Email)).ShouldBe(HttpStatusCode.OK, "the old address works until the new one is confirmed");

        var token = await TokenFrom(next, "Confirm your new email address");
        CapturedEmails.LinkIn(factory.Emails.To(next).Single()).GetLeftPart(UriPartial.Path).ShouldBe($"{ApiFactory.WebOrigin}/confirm-email");

        var confirmed = await Confirm(token);
        confirmed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(confirmed)).GetProperty("email").GetString().ShouldBe(next);

        (await SignInStatus(user.Email)).ShouldBe(HttpStatusCode.Unauthorized);
        (await SignInStatus(next)).ShouldBe(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("user").GetProperty("email").GetString()
            .ShouldBe(next, "sessions carry on with the new address");
        (await Confirm(token)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, "links work once");

        await factory.DispatchOutboxAsync();
        var notice = factory.Emails.To(user.Email).Single(m => m.Subject == "Your email address was changed");
        notice.TextBody.ShouldContain(next);
        CapturedEmails.LinkIn(notice).GetLeftPart(UriPartial.Path).ShouldBe($"{ApiFactory.WebOrigin}/undo-email-change");

        var events = await EventsFor(user.Id);
        events.ShouldContain(SecurityEventTypes.EmailChangeRequested);
        events.ShouldContain(SecurityEventTypes.EmailChanged);
    }

    [Fact]
    public async Task The_previous_address_can_undo_a_change_it_did_not_make()
    {
        var user = await Account();
        var owner = await SignedIn(user.Email, AndroidChrome);
        var intruder = await SignedIn(user.Email);
        var theirs = NewEmail("intruder");

        (await ChangeEmail(intruder, theirs)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Confirm(await TokenFrom(theirs, "Confirm your new email address"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var undo = await TokenFrom(user.Email, "Your email address was changed");

        var undone = await Undo(undo);

        undone.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(undone)).GetProperty("email").GetString().ShouldBe(user.Email);
        (await intruder.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "everyone is signed out");
        (await owner.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await SignInStatus(theirs)).ShouldBe(HttpStatusCode.Unauthorized);
        (await Undo(undo)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, "links work once");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).ShouldContain(m => m.Subject == "Reset your password", "whoever made the change knew the password");
        factory.Emails.To(theirs).ShouldNotContain(m => m.Subject == "Your email address was changed", "an undo is not offered back");
        (await EventsFor(user.Id)).ShouldContain(SecurityEventTypes.EmailChangeUndone);
    }

    [Fact]
    public async Task An_address_that_belongs_to_another_account_gets_a_warning_not_a_link()
    {
        var user = await Account();
        var other = await Account(NewEmail("wanjiku"));
        var client = await SignedIn(user.Email);

        var asked = await ChangeEmail(client, other.Email.ToUpperInvariant());

        asked.StatusCode.ShouldBe(HttpStatusCode.Accepted, "the same answer as for a free address");
        await factory.DispatchOutboxAsync();
        var warning = factory.Emails.To(other.Email).ShouldHaveSingleItem();
        warning.Subject.ShouldBe("Someone tried to use your email address");
        warning.TextBody.ShouldContain("nothing was changed");
        (await InDb(db => db.Set<VerificationToken>().CountAsync(t => t.UserId == user.Id && t.Purpose == TokenPurpose.EmailChange, Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task Changing_email_needs_the_current_password_and_counts_wrong_guesses()
    {
        var user = await Account();
        var client = await SignedIn(user.Email);

        var wrong = await ChangeEmail(client, NewEmail(), "not my password");

        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await FieldError(wrong, "currentPassword")).ShouldBe("Your current password is incorrect.");
        (await InDb(db => db.Set<PasswordCredential>().SingleAsync(c => c.UserId == user.Id, Ct))).FailedAttempts.ShouldBe(1);
        (await EventsFor(user.Id)).ShouldContain(SecurityEventTypes.EmailChangeFailed);

        var same = await ChangeEmail(client, user.Email.ToUpperInvariant());
        same.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await FieldError(same, "newEmail")).ShouldBe("This is already your email address.");

        var invalid = await ChangeEmail(client, "not-an-address");
        (await FieldError(invalid, "newEmail")).ShouldBe("Enter a valid email address.");
    }

    [Fact]
    public async Task Asking_again_sends_one_email_and_only_the_newest_link_works()
    {
        var user = await Account();
        var client = await SignedIn(user.Email);
        var first = NewEmail("first");
        var second = NewEmail("second");

        (await ChangeEmail(client, first)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await factory.DispatchOutboxAsync();
        (await ChangeEmail(client, first)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await factory.DispatchOutboxAsync();
        factory.Emails.To(first).Count.ShouldBe(1, "a repeat within a minute sends nothing more");
        var firstToken = await TokenFrom(first, "Confirm your new email address");

        (await ChangeEmail(client, second)).StatusCode.ShouldBe(HttpStatusCode.Accepted, "a corrected typo goes out at once");
        var secondToken = await TokenFrom(second, "Confirm your new email address");

        (await Confirm(firstToken)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await Confirm(secondToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // ---- devices ----

    [Fact]
    public async Task The_device_list_shows_this_device_first_and_can_sign_others_out()
    {
        var user = await Account();
        var laptop = await SignedIn(user.Email, WindowsChrome);
        var phone = await SignedIn(user.Email, AndroidChrome);

        var sessions = await laptop.GetFromJsonAsync<JsonElement[]>("/api/v1/me/sessions", Ct);

        sessions!.Length.ShouldBe(2);
        sessions[0].GetProperty("current").GetBoolean().ShouldBeTrue();
        sessions[0].GetProperty("device").GetString().ShouldBe("Chrome on Windows");
        sessions[1].GetProperty("device").GetString().ShouldBe("Chrome on Android");
        var phoneId = sessions[1].GetProperty("id").GetGuid();

        (await laptop.DeleteAsync($"/api/v1/me/sessions/{sessions[0].GetProperty("id").GetGuid()}", Ct)).StatusCode
            .ShouldBe(HttpStatusCode.Conflict, "this device signs out with Sign out");
        (await laptop.DeleteAsync($"/api/v1/me/sessions/{phoneId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await phone.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await laptop.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await laptop.DeleteAsync($"/api/v1/me/sessions/{phoneId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await laptop.GetFromJsonAsync<JsonElement[]>("/api/v1/me/sessions", Ct))!.Length.ShouldBe(1);
        (await EventsFor(user.Id)).ShouldContain(SecurityEventTypes.SessionRevoked);
    }

    [Fact]
    public async Task Signing_out_everywhere_else_keeps_this_device()
    {
        var user = await Account();
        var laptop = await SignedIn(user.Email);
        var phone = await SignedIn(user.Email, AndroidChrome);
        var tablet = await SignedIn(user.Email, AndroidChrome);

        var response = await laptop.PostAsync("/api/v1/me/sessions/end-others", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(response)).GetProperty("ended").GetInt32().ShouldBe(2);
        (await phone.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await tablet.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await laptop.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Nobody_can_see_or_end_someone_elses_sessions()
    {
        var mine = await Account();
        var theirs = await Account(NewEmail("wanjiku"));
        var me = await SignedIn(mine.Email);
        var them = await SignedIn(theirs.Email);
        var theirSession = (await them.GetFromJsonAsync<JsonElement[]>("/api/v1/me/sessions", Ct))![0].GetProperty("id").GetGuid();

        (await me.GetFromJsonAsync<JsonElement[]>("/api/v1/me/sessions", Ct))!.ShouldAllBe(s => s.GetProperty("id").GetGuid() != theirSession);
        (await me.DeleteAsync($"/api/v1/me/sessions/{theirSession}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await them.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // ---- agreements ----

    [Fact]
    public async Task Accepted_agreements_are_listed_and_every_version_stays_readable()
    {
        var user = await Account();
        var now = factory.Time.GetUtcNow();
        await InDb(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("DELETE FROM compliance.agreement_acceptances; DELETE FROM compliance.legal_documents;", Ct);
            var terms1 = LegalDocument.Publish(LegalDocumentKind.Terms, null, "Terms of use", "First terms.", null, user.Id, now.AddDays(-10)).Value;
            var privacy1 = LegalDocument.Publish(LegalDocumentKind.Privacy, null, "Privacy notice", "First notice.", null, user.Id, now.AddDays(-10)).Value;
            var terms2 = LegalDocument.Publish(LegalDocumentKind.Terms, terms1, "Terms of use", "Second terms.", "Clearer refunds.", user.Id, now.AddDays(-1)).Value;
            db.AddRange(terms1, privacy1, terms2);
            db.Add(AgreementAcceptance.Record(user.Id, terms1, now.AddDays(-9), null, null));
            db.Add(AgreementAcceptance.Record(user.Id, privacy1, now.AddDays(-9), null, null));
            return await db.SaveChangesAsync(Ct);
        });
        var client = await SignedIn(user.Email);

        var accepted = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/me/agreements", Ct);

        accepted!.Select(a => (a.GetProperty("kind").GetString(), a.GetProperty("version").GetInt32(), a.GetProperty("isCurrent").GetBoolean()))
            .ShouldBe([("Terms", 1, false), ("Privacy", 1, true)]);

        var old = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/legal/terms/versions/1", Ct);
        old.GetProperty("body").GetString().ShouldBe("First terms.");
        (await factory.CreateClient().GetAsync("/api/v1/legal/terms/versions/9", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.CreateClient().GetAsync("/api/v1/legal/unknown/versions/1", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
