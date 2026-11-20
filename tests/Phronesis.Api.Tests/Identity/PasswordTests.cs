using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Identity;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Testing.Builders;

namespace Phronesis.Api.Tests.Identity;

[Collection(nameof(SharedDatabase))]
public sealed class PasswordTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string OldPassword = "my first long password";
    private const string NewPassword = "a brand new long sentence";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- arrange ----

    private async Task<User> Account(UserBuilder? builder = null)
    {
        var user = (builder ?? A.User()).WithDisplayName("Achieng Odhiambo").Build();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        db.Add(user);
        db.Add(PasswordCredential.Create(user.Id, scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(OldPassword), factory.Time.GetUtcNow()));
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private Task<List<string>> EventsFor(Guid userId) =>
        InDb(db => db.Set<SecurityEvent>().Where(e => e.UserId == userId).OrderBy(e => e.OccurredAt).ThenBy(e => e.Id).Select(e => e.Type).ToListAsync(Ct));

    // ---- act ----

    private Task<HttpResponseMessage> SignIn(string email, string password) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password }, Ct);

    private async Task<HttpClient> SignedIn(string email, string password)
    {
        var response = await SignIn(email, password);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString());
        return client;
    }

    private Task<HttpResponseMessage> Forgot(string email) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/password/forgot", new { email }, Ct);

    private Task<HttpResponseMessage> Reset(string token, string password) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/password/reset", new { token, password }, Ct);

    private static Task<HttpResponseMessage> Change(HttpClient client, string currentPassword, string newPassword) =>
        client.PostAsJsonAsync("/api/v1/me/password", new { currentPassword, newPassword }, Ct);

    private async Task<string> ResetToken(string email)
    {
        await factory.DispatchOutboxAsync();
        var message = factory.Emails.To(email).Last(m => m.Subject == "Reset your password");
        return Uri.UnescapeDataString(CapturedEmails.LinkIn(message).Query.Split('=', 2)[1]);
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> FieldError(HttpResponseMessage response, string field) =>
        (await Body(response)).GetProperty("errors").GetProperty(field)[0].GetString()!;

    // ---- reset ----

    [Fact]
    public async Task Resetting_by_email_sets_the_new_password_and_signs_out_everywhere()
    {
        var user = await Account();
        var phone = await SignedIn(user.Email, OldPassword);

        (await Forgot(user.Email.ToUpperInvariant())).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var token = await ResetToken(user.Email);
        CapturedEmails.LinkIn(factory.Emails.To(user.Email).Single(m => m.Subject == "Reset your password"))
            .GetLeftPart(UriPartial.Path).ShouldBe($"{ApiFactory.WebOrigin}/reset-password");

        (await Reset(token, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await phone.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "existing sessions end");
        (await SignIn(user.Email, OldPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await SignIn(user.Email, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Reset(token, "yet another long password")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, "links work once");

        await factory.DispatchOutboxAsync();
        var alert = factory.Emails.To(user.Email).Single(m => m.Subject == "Your password was changed");
        alert.TextBody.ShouldContain(" EAT");
        CapturedEmails.LinkIn(alert).GetLeftPart(UriPartial.Path).ShouldBe($"{ApiFactory.WebOrigin}/forgot-password");

        var events = await EventsFor(user.Id);
        events.ShouldContain(SecurityEventTypes.PasswordResetRequested);
        events.ShouldContain(SecurityEventTypes.SessionsRevoked);
        events.ShouldContain(SecurityEventTypes.PasswordReset);
    }

    [Fact]
    public async Task Asking_for_a_reset_reveals_nothing_about_the_address()
    {
        var unknown = await Forgot($"nobody-{Guid.NewGuid():N}@example.test");
        var suspended = await Account(A.User().Suspended());

        unknown.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Forgot(suspended.Email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await factory.DispatchOutboxAsync();
        factory.Emails.To(suspended.Email).ShouldBeEmpty("suspended accounts cannot reset their way back in");
    }

    [Fact]
    public async Task An_unconfirmed_account_is_sent_its_confirmation_link_instead()
    {
        var pending = await Account(A.User().Pending());

        await Forgot(pending.Email);
        await factory.DispatchOutboxAsync();

        factory.Emails.To(pending.Email).Select(m => m.Subject).ShouldBe(["Confirm your email address"]);
    }

    [Fact]
    public async Task Requests_are_limited_to_one_link_a_minute()
    {
        var user = await Account();

        await Forgot(user.Email);
        await factory.DispatchOutboxAsync();
        await Forgot(user.Email);
        await factory.DispatchOutboxAsync();

        factory.Emails.To(user.Email).Count(m => m.Subject == "Reset your password").ShouldBe(1);
    }

    [Fact]
    public async Task Reset_links_expire_after_an_hour()
    {
        var user = await Account();
        await Forgot(user.Email);
        var token = await ResetToken(user.Email);

        factory.Time.Advance(VerificationPolicy.PasswordResetLifetime + TimeSpan.FromSeconds(1));

        (await Reset(token, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await SignIn(user.Email, OldPassword)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_refused_new_password_leaves_the_link_usable()
    {
        var user = await Account();
        await Forgot(user.Email);
        var token = await ResetToken(user.Email);

        (await FieldError(await Reset(token, "too short"), "password")).ShouldStartWith("Use 12 to 128 characters.");
        (await FieldError(await Reset(token, ApiFactory.KnownBreachedPasswords.Breached), "password")).ShouldBe(PasswordPolicy.BreachedMessage);
        (await FieldError(await Reset(token, user.Email), "password")).ShouldBe(PasswordPolicy.PersonalMessage);
        (await FieldError(await Reset(token, "Achieng Odhiambo"), "password")).ShouldBe(PasswordPolicy.PersonalMessage, "the name, too, if 12+ characters");

        (await Reset(token, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Resetting_unlocks_a_locked_account()
    {
        var user = await Account();
        for (var i = 0; i < LockoutPolicy.MaxFailedAttempts; i++)
        {
            await SignIn(user.Email, "wrong password " + i);
        }

        (await Body(await SignIn(user.Email, OldPassword))).GetProperty("code").GetString().ShouldBe("auth.account_locked");

        await Forgot(user.Email);
        (await Reset(await ResetToken(user.Email), NewPassword)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await SignIn(user.Email, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // ---- change ----

    [Fact]
    public async Task Changing_the_password_keeps_this_session_and_signs_out_the_others()
    {
        var user = await Account();
        var laptop = await SignedIn(user.Email, OldPassword);
        var phone = await SignedIn(user.Email, OldPassword);

        (await Change(laptop, OldPassword, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await laptop.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await phone.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await SignIn(user.Email, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await EventsFor(user.Id)).ShouldContain(SecurityEventTypes.PasswordChanged);
        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).ShouldContain(m => m.Subject == "Your password was changed");
    }

    [Fact]
    public async Task A_wrong_current_password_counts_towards_lockout()
    {
        var user = await Account();
        var client = await SignedIn(user.Email, OldPassword);

        for (var i = 1; i < LockoutPolicy.MaxFailedAttempts; i++)
        {
            (await FieldError(await Change(client, "not my password " + i, NewPassword), "currentPassword"))
                .ShouldBe("Your current password is incorrect.");
        }

        var locked = await Change(client, "not my password 5", NewPassword);
        locked.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Body(locked)).GetProperty("code").GetString().ShouldBe("auth.account_locked");
        (await Change(client, OldPassword, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, "even the right one while locked");
        (await EventsFor(user.Id)).Count(e => e == SecurityEventTypes.PasswordChangeFailed).ShouldBe(4);
    }

    [Fact]
    public async Task The_new_password_must_meet_the_policy_and_differ_from_the_old_one()
    {
        var user = await Account();
        var client = await SignedIn(user.Email, OldPassword);

        (await FieldError(await Change(client, OldPassword, OldPassword), "newPassword")).ShouldBe("Choose a password different from your current one.");
        (await FieldError(await Change(client, OldPassword, ApiFactory.KnownBreachedPasswords.Breached), "newPassword")).ShouldBe(PasswordPolicy.BreachedMessage);
        (await FieldError(await Change(client, OldPassword, "short"), "newPassword")).ShouldStartWith("Use 12 to 128 characters.");

        (await SignIn(user.Email, OldPassword)).StatusCode.ShouldBe(HttpStatusCode.OK, "nothing changed");
    }
}
