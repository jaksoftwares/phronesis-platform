using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Testing;
using Phronesis.Testing.Builders;

namespace Phronesis.Api.Tests.Identity;

/// <summary>
/// The API with a controllable clock (also used by token validation), for lockout, rotation and link
/// expiry timing, and with outgoing email captured instead of sent.
/// </summary>
public sealed class IdentityFactory(PostgresFixture postgres) : ApiFactory(postgres)
{
    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    public CapturedEmails Emails { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(Time);
            s.RemoveAll<IEmailSender>();
            s.AddSingleton<IEmailSender>(Emails);
        });
    }

    /// <summary>Runs the outbox until it is empty, as the background dispatcher would (it is off in tests).</summary>
    public async Task DispatchOutboxAsync()
    {
        // Other test classes share the database and leave messages behind, so one batch may not reach this test's.
        while (true)
        {
            await using var scope = Services.CreateAsyncScope();
            if (await scope.ServiceProvider.GetRequiredService<Phronesis.Infrastructure.Jobs.OutboxProcessor>().DispatchBatchAsync(500, CancellationToken.None) == 0)
            {
                return;
            }
        }
    }
}

[Collection(nameof(SharedDatabase))]
public sealed class SignInTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Password = "correct horse battery staple";
    private const string CookieName = "__Secure-phronesis_session";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- arrange ----

    private async Task<User> Account(UserBuilder? builder = null, params RoleDefinition[] roles)
    {
        var user = (builder ?? A.User()).Build();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        db.Add(user);
        db.Add(PasswordCredential.Create(user.Id, hasher.Hash(Password), factory.Time.GetUtcNow()));
        foreach (var role in roles)
        {
            db.Add(RoleAssignment.Create(user.Id, await db.Set<Role>().SingleAsync(r => r.Key == role.Key, Ct), null, factory.Time.GetUtcNow()));
        }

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

    private Task<HttpResponseMessage> SignIn(string email, string password = Password) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password }, Ct);

    private Task<HttpResponseMessage> PostWithCookie(string path, string? cookie, string? origin = ApiFactory.WebOrigin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", $"{CookieName}={cookie}");
        }

        return factory.CreateClient().SendAsync(request, Ct);
    }

    private Task<HttpResponseMessage> Refresh(string? cookie, string? origin = ApiFactory.WebOrigin) => PostWithCookie("/api/v1/auth/refresh", cookie, origin);

    private Task<HttpResponseMessage> Me(string accessToken)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client.GetAsync("/api/v1/auth/me", Ct);
    }

    private static string SetCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CookieName + "=", StringComparison.Ordinal));

    private static string CookieValue(HttpResponseMessage response) => SetCookie(response).Split(';')[0][(CookieName.Length + 1)..];

    private static async Task<string> AccessToken(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;

    private static async Task<string> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString()!;

    // ---- sign-in ----

    [Fact]
    public async Task Signing_in_returns_an_access_token_and_sets_a_locked_down_session_cookie()
    {
        var user = await Account(A.User().WithEmail($"amina-{Guid.NewGuid():N}@example.co.ke"), Roles.Learner);

        var response = await SignIn(user.Email.ToUpperInvariant());

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.EnumerateObject().Select(p => p.Name).ShouldBe(["accessToken", "expiresAt"], "the refresh token must never be in a body");
        (body.GetProperty("expiresAt").GetDateTimeOffset() - factory.Time.GetUtcNow()).ShouldBe(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

        var cookie = SetCookie(response).ToLowerInvariant();
        cookie.ShouldContain("httponly");
        cookie.ShouldContain("secure");
        cookie.ShouldContain("samesite=lax");
        cookie.ShouldContain("path=/api/v1/auth");
        cookie.ShouldContain("expires=");

        var me = await (await Me(body.GetProperty("accessToken").GetString()!)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        me.GetProperty("user").GetProperty("id").GetGuid().ShouldBe(user.Id);
        me.GetProperty("user").GetProperty("displayName").GetString().ShouldBe("Test Person");
        me.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["learner"]);
        me.GetProperty("surfaces").EnumerateArray().Select(r => r.GetString()).ShouldBe(["learn", "account"]);

        (await EventsFor(user.Id)).ShouldBe([SecurityEventTypes.SignInSucceeded]);
        (await InDb(db => db.Set<User>().SingleAsync(u => u.Id == user.Id, Ct))).LastSignInAt.ShouldNotBeNull();
        (await InDb(db => db.Set<Session>().CountAsync(s => s.UserId == user.Id, Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task Stored_refresh_tokens_are_hashes_never_the_cookie_value()
    {
        var user = await Account();
        var response = await SignIn(user.Email);

        var session = await InDb(db => db.Set<Session>().SingleAsync(s => s.UserId == user.Id, Ct));
        session.TokenHash.ShouldBe(RefreshTokens.Hash(CookieValue(response)));
        session.TokenHash.ShouldNotBe(CookieValue(response));
    }

    [Fact]
    public async Task A_wrong_password_and_an_unknown_email_get_the_same_answer()
    {
        var user = await Account();

        var wrong = await SignIn(user.Email, "not the password at all");
        var unknown = await SignIn($"nobody-{Guid.NewGuid():N}@example.test");

        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        unknown.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var a = await wrong.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var b = await unknown.Content.ReadFromJsonAsync<JsonElement>(Ct);
        (a.GetProperty("code").GetString(), a.GetProperty("title").GetString())
            .ShouldBe((b.GetProperty("code").GetString(), b.GetProperty("title").GetString()));
        a.GetProperty("code").GetString().ShouldBe("auth.invalid_credentials");
        wrong.Headers.Contains("Set-Cookie").ShouldBeFalse();
        (await EventsFor(user.Id)).ShouldBe([SecurityEventTypes.SignInFailed]);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_for_fifteen_minutes()
    {
        var user = await Account();

        for (var i = 1; i <= 4; i++)
        {
            (await Code(await SignIn(user.Email, "wrong password " + i))).ShouldBe("auth.invalid_credentials");
        }

        var fifth = await SignIn(user.Email, "wrong password 5");
        fifth.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Code(fifth)).ShouldBe("auth.account_locked");

        // Even the right password is refused while locked.
        (await Code(await SignIn(user.Email))).ShouldBe("auth.account_locked");

        factory.Time.Advance(LockoutPolicy.Duration + TimeSpan.FromSeconds(1));
        (await SignIn(user.Email)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var events = await EventsFor(user.Id);
        events.Count(e => e == SecurityEventTypes.SignInFailed).ShouldBe(4);
        events.ShouldContain(SecurityEventTypes.AccountLocked);
        events.ShouldContain(SecurityEventTypes.SignInWhileLocked);
        events[^1].ShouldBe(SecurityEventTypes.SignInSucceeded);
    }

    [Fact]
    public async Task A_successful_sign_in_resets_the_failure_count()
    {
        var user = await Account();
        for (var i = 0; i < 4; i++)
        {
            await SignIn(user.Email, "wrong password");
        }

        (await SignIn(user.Email)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Code(await SignIn(user.Email, "wrong password"))).ShouldBe("auth.invalid_credentials");
    }

    [Fact]
    public async Task Accounts_that_may_not_sign_in_are_told_why_only_after_the_right_password()
    {
        var pending = await Account(A.User().Pending());
        var suspended = await Account(A.User().Suspended());
        var closed = await Account(A.User().Deactivated());

        (await Code(await SignIn(pending.Email))).ShouldBe("auth.email_not_verified");
        (await Code(await SignIn(suspended.Email))).ShouldBe("auth.account_suspended");
        (await Code(await SignIn(closed.Email))).ShouldBe("auth.invalid_credentials");

        (await Code(await SignIn(suspended.Email, "a wrong password"))).ShouldBe("auth.invalid_credentials");
        (await InDb(db => db.Set<Session>().CountAsync(s => s.UserId == pending.Id || s.UserId == suspended.Id || s.UserId == closed.Id, Ct))).ShouldBe(0);
        (await EventsFor(suspended.Id)).ShouldBe([SecurityEventTypes.SignInRefused, SecurityEventTypes.SignInFailed]);
    }

    [Fact]
    public async Task Empty_forms_are_rejected_with_field_errors() =>
        (await (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email = "", password = "" }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(p => p.Name).Order()
            .ShouldBe(["email", "password"]);

    // ---- refresh ----

    [Fact]
    public async Task Refreshing_replaces_the_cookie_and_issues_a_new_access_token()
    {
        var user = await Account();
        var signIn = await SignIn(user.Email);
        var first = CookieValue(signIn);

        factory.Time.Advance(TimeSpan.FromMinutes(9));
        var refreshed = await Refresh(first);

        refreshed.StatusCode.ShouldBe(HttpStatusCode.OK);
        var second = CookieValue(refreshed);
        second.ShouldNotBe(first);
        (await Me(await AccessToken(refreshed))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Refresh(second)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Two_tabs_refreshing_at_once_do_not_end_the_session()
    {
        var user = await Account();
        var first = CookieValue(await SignIn(user.Email));
        var second = CookieValue(await Refresh(first));

        var race = await Refresh(first);

        race.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Code(race)).ShouldBe("auth.refresh_superseded");
        race.Headers.Contains("Set-Cookie").ShouldBeFalse("the newer cookie set for the other tab must survive");
        (await Refresh(second)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Reusing_an_old_refresh_token_ends_the_session_everywhere()
    {
        var user = await Account();
        var signIn = await SignIn(user.Email);
        var stolen = CookieValue(signIn);
        var refreshed = await Refresh(stolen);
        var current = CookieValue(refreshed);
        var accessToken = await AccessToken(refreshed);

        factory.Time.Advance(SessionPolicy.RotationGrace + TimeSpan.FromSeconds(1));
        var reuse = await Refresh(stolen);

        reuse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Code(reuse)).ShouldBe("auth.session_ended");
        (await Refresh(current)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "the legitimate holder is signed out too");
        (await Me(accessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "the access token stops working at once");

        var session = await InDb(db => db.Set<Session>().SingleAsync(s => s.UserId == user.Id, Ct));
        session.EndReason.ShouldBe(SessionEndReason.TokenReuse);
        (await EventsFor(user.Id)).ShouldContain(SecurityEventTypes.RefreshTokenReused);
    }

    [Fact]
    public async Task Sessions_end_after_a_week_without_use()
    {
        var user = await Account();
        var cookie = CookieValue(await SignIn(user.Email));

        factory.Time.Advance(SessionPolicy.IdleLifetime + TimeSpan.FromMinutes(1));

        (await Code(await Refresh(cookie))).ShouldBe("auth.session_ended");
    }

    [Fact]
    public async Task Refresh_is_refused_without_a_cookie_or_from_another_site()
    {
        var user = await Account();
        var cookie = CookieValue(await SignIn(user.Email));

        (await Code(await Refresh(null))).ShouldBe("auth.session_ended");
        (await Code(await Refresh("not-a-real-token"))).ShouldBe("auth.session_ended");

        var foreign = await Refresh(cookie, origin: "https://evil.example");
        foreign.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Code(foreign)).ShouldBe("auth.untrusted_origin");
        (await Code(await Refresh(cookie, origin: null))).ShouldBe("auth.untrusted_origin");

        (await Refresh(cookie)).StatusCode.ShouldBe(HttpStatusCode.OK, "refused requests must not have consumed the token");
    }

    [Fact]
    public async Task A_suspended_account_cannot_refresh_even_before_its_sessions_are_ended()
    {
        var user = await Account();
        var cookie = CookieValue(await SignIn(user.Email));
        await InDb(async db =>
        {
            var stored = await db.Set<User>().SingleAsync(u => u.Id == user.Id, Ct);
            stored.Suspend("Investigation", Guid.CreateVersion7(), factory.Time.GetUtcNow());
            stored.ClearDomainEvents();
            return await db.SaveChangesAsync(Ct);
        });

        (await Code(await Refresh(cookie))).ShouldBe("auth.session_ended");
        (await InDb(db => db.Set<Session>().SingleAsync(s => s.UserId == user.Id, Ct))).EndReason.ShouldBe(SessionEndReason.AccountStatusChanged);
    }

    [Fact]
    public async Task Suspension_ends_every_session_and_their_access_tokens_stop_working()
    {
        var user = await Account();
        var phone = await SignIn(user.Email);
        var laptop = await SignIn(user.Email);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var handler = scope.ServiceProvider.GetServices<IDomainEventHandler<UserStatusChanged>>().Single();
            await handler.Handle(new UserStatusChanged(user.Id, AccountStatus.Active, AccountStatus.Suspended, Guid.CreateVersion7(), factory.Time.GetUtcNow()), Ct);
        }

        (await Me(await AccessToken(phone))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Me(await AccessToken(laptop))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Refresh(CookieValue(laptop))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await InDb(db => db.Set<Session>().Where(s => s.UserId == user.Id).Select(s => s.EndReason).ToListAsync(Ct)))
            .ShouldAllBe(r => r == SessionEndReason.AccountStatusChanged);
        (await EventsFor(user.Id)).ShouldContain(SecurityEventTypes.SessionsRevoked);
    }

    // ---- sign-out ----

    [Fact]
    public async Task Signing_out_ends_the_session_clears_the_cookie_and_stops_the_access_token()
    {
        var user = await Account();
        var signIn = await SignIn(user.Email);
        var cookie = CookieValue(signIn);
        var accessToken = await AccessToken(signIn);
        (await Me(accessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var signOut = await PostWithCookie("/api/v1/auth/sign-out", cookie);

        signOut.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        SetCookie(signOut).ShouldContain("expires=Thu, 01 Jan 1970", Case.Insensitive);
        (await Me(accessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Refresh(cookie)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await EventsFor(user.Id))[^1].ShouldBe(SecurityEventTypes.SignedOut);
    }

    [Fact]
    public async Task Signing_out_only_ends_this_device()
    {
        var user = await Account();
        var phone = await SignIn(user.Email);
        var laptop = await SignIn(user.Email);

        await PostWithCookie("/api/v1/auth/sign-out", CookieValue(phone));

        (await Me(await AccessToken(laptop))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Me_reflects_the_current_roles_not_those_in_the_token()
    {
        var user = await Account(roles: Roles.Learner);
        var token = await AccessToken(await SignIn(user.Email));
        await InDb(async db =>
        {
            db.Add(RoleAssignment.Create(user.Id, await db.Set<Role>().SingleAsync(r => r.Key == "guardian", Ct), null, factory.Time.GetUtcNow()));
            return await db.SaveChangesAsync(Ct);
        });

        var me = await (await Me(token)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        me.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["guardian", "learner"]);
        me.GetProperty("surfaces").EnumerateArray().Select(r => r.GetString()).ShouldBe(["learn", "family", "account"]);
    }

    [Fact]
    public async Task Staff_get_no_session_from_a_password_alone()
    {
        var user = await Account(roles: Roles.Admin);

        var response = await SignIn(user.Email);

        // Two-step verification comes first (MfaTests covers the rest of the journey).
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("purpose").GetString().ShouldBe("Enrol");
        (await InDb(db => db.Set<Session>().CountAsync(s => s.UserId == user.Id, Ct))).ShouldBe(0);
    }
}
