using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Testing.Builders;

namespace Phronesis.Api.Tests.Identity;

[Collection(nameof(SharedDatabase))]
public sealed class MfaTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Password = "a long sentence for testing";
    private const string CookieName = "__Secure-phronesis_session";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- arrange ----

    private async Task<User> Account(params RoleDefinition[] roles)
    {
        var user = A.User().Build();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        db.Add(user);
        db.Add(PasswordCredential.Create(user.Id, scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(Password), factory.Time.GetUtcNow()));
        foreach (var role in roles)
        {
            db.Add(RoleAssignment.Create(user.Id, await db.Set<Role>().SingleAsync(r => r.Key == role.Key, Ct), null, factory.Time.GetUtcNow()));
        }

        await db.SaveChangesAsync(Ct);
        return user;
    }

    private async Task Grant(User user, RoleDefinition role)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        db.Add(RoleAssignment.Create(user.Id, await db.Set<Role>().SingleAsync(r => r.Key == role.Key, Ct), null, factory.Time.GetUtcNow()));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private static byte[] FromBase32(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in value)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }

    /// <summary>The code the person's authenticator app shows now. Moves the clock on first, so codes are never reused.</summary>
    private string CodeNow(byte[] secret)
    {
        factory.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        return Totp.CodeAt(secret, Totp.StepAt(factory.Time.GetUtcNow()));
    }

    // ---- act ----

    private HttpClient Bearer(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private Task<HttpResponseMessage> SignIn(User user) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email = user.Email, password = Password }, Ct);

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static string CookieValue(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CookieName + "=", StringComparison.Ordinal)).Split(';')[0][(CookieName.Length + 1)..];

    private Task<HttpResponseMessage> Refresh(string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        request.Headers.Add("Origin", ApiFactory.WebOrigin);
        request.Headers.Add("Cookie", $"{CookieName}={cookie}");
        return factory.CreateClient().SendAsync(request, Ct);
    }

    /// <summary>Signs in a member without two-step and turns it on from account settings.</summary>
    private async Task<(byte[] Secret, string[] RecoveryCodes)> EnableFromAccount(User user)
    {
        var signIn = await SignIn(user);
        signIn.StatusCode.ShouldBe(HttpStatusCode.OK);
        var client = Bearer((await Body(signIn)).GetProperty("accessToken").GetString()!);

        var setup = await Body(await client.PostAsJsonAsync("/api/v1/me/mfa/setup", new { currentPassword = Password }, Ct));
        var secret = FromBase32(setup.GetProperty("secret").GetString()!);
        var confirmed = await client.PostAsJsonAsync("/api/v1/me/mfa/setup/confirm", new { code = CodeNow(secret) }, Ct);
        confirmed.StatusCode.ShouldBe(HttpStatusCode.OK);
        var codes = (await Body(confirmed)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToArray();
        return (secret, codes);
    }

    private async Task<string> Challenge(User user, string purpose)
    {
        var response = await SignIn(user);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse("no session before the second step");
        var body = await Body(response);
        body.GetProperty("purpose").GetString().ShouldBe(purpose);
        body.TryGetProperty("accessToken", out _).ShouldBeFalse();
        return body.GetProperty("challengeToken").GetString()!;
    }

    private Task<HttpResponseMessage> Verify(string challenge, string code) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/mfa/verify", new { challengeToken = challenge, code }, Ct);

    // ---- members who turn it on ----

    [Fact]
    public async Task Turning_it_on_makes_sign_in_ask_for_a_code()
    {
        var user = await Account(Roles.Learner);
        var (secret, recovery) = await EnableFromAccount(user);
        recovery.Length.ShouldBe(10);

        var challenge = await Challenge(user, "Verify");
        var verified = await Verify(challenge, CodeNow(secret));

        verified.StatusCode.ShouldBe(HttpStatusCode.OK);
        CookieValue(verified).ShouldNotBeEmpty();
        var me = await Bearer((await Body(verified)).GetProperty("accessToken").GetString()!).GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct);
        me.GetProperty("mfa").GetProperty("enabled").GetBoolean().ShouldBeTrue();
        (await Verify(challenge, CodeNow(secret))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "a challenge works once");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).ShouldContain(m => m.Subject == "Two-step verification is on");
    }

    [Fact]
    public async Task The_secret_is_stored_encrypted()
    {
        var user = await Account(Roles.Learner);
        var (secret, _) = await EnableFromAccount(user);

        var stored = await InDb(db => db.Set<Authenticator>().SingleAsync(a => a.UserId == user.Id, Ct));
        stored.ProtectedSecret.ShouldStartWith("v1.");
        stored.ProtectedSecret.ShouldNotContain(Totp.ToBase32(secret));
        stored.RecoveryCodes.ShouldAllBe(c => c.CodeHash.Length == 64);
    }

    [Fact]
    public async Task A_code_cannot_be_used_twice()
    {
        var user = await Account(Roles.Learner);
        var (secret, _) = await EnableFromAccount(user);
        var code = CodeNow(secret);

        (await Verify(await Challenge(user, "Verify"), code)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var replay = await Verify(await Challenge(user, "Verify"), code);

        replay.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Body(replay)).GetProperty("errors").GetProperty("code")[0].GetString()!.ShouldStartWith("That code isn't right.");
    }

    [Fact]
    public async Task A_recovery_code_works_once_and_the_holder_is_told()
    {
        var user = await Account(Roles.Guardian);
        var (_, recovery) = await EnableFromAccount(user);

        (await Verify(await Challenge(user, "Verify"), recovery[3].ToUpperInvariant())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Verify(await Challenge(user, "Verify"), recovery[3])).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).Single(m => m.Subject == "A recovery code was used").TextBody.ShouldContain("You have 9 left");
    }

    [Fact]
    public async Task Wrong_codes_count_towards_lockout_and_end_the_challenge()
    {
        var user = await Account(Roles.Learner);
        var (secret, _) = await EnableFromAccount(user);
        var challenge = await Challenge(user, "Verify");

        for (var i = 0; i < 4; i++)
        {
            (await Verify(challenge, "000000")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        var fifth = await Verify(challenge, "000000");
        (await Code(fifth)).ShouldBe("auth.account_locked");
        (await Code(await Verify(challenge, CodeNow(secret)))).ShouldBe("auth.mfa_challenge_ended");
        (await Code(await SignIn(user))).ShouldBe("auth.account_locked", "the password alone can't get round it");
    }

    [Fact]
    public async Task Entering_the_password_again_does_not_clear_wrong_codes()
    {
        var user = await Account(Roles.Learner);
        await EnableFromAccount(user);

        // Four wrong codes, then a fresh challenge with the right password: the fifth wrong code still locks the account.
        var first = await Challenge(user, "Verify");
        for (var i = 0; i < 4; i++)
        {
            (await Verify(first, "000000")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await Code(await Verify(await Challenge(user, "Verify"), "000000"))).ShouldBe("auth.account_locked");
    }

    [Fact]
    public async Task Setting_it_up_needs_the_password_and_wrong_ones_lock_the_account()
    {
        var user = await Account(Roles.Learner);
        var client = Bearer((await Body(await SignIn(user))).GetProperty("accessToken").GetString()!);

        var wrong = await client.PostAsJsonAsync("/api/v1/me/mfa/setup", new { currentPassword = "not the password" }, Ct);
        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Body(wrong)).GetProperty("errors").GetProperty("currentPassword")[0].GetString().ShouldBe("Your current password is incorrect.");
        (await client.PostAsJsonAsync("/api/v1/me/mfa/setup/confirm", new { code = "000000" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict, "nothing was started");

        for (var i = 0; i < 3; i++)
        {
            await client.PostAsJsonAsync("/api/v1/me/mfa/setup", new { currentPassword = "not the password" }, Ct);
        }

        (await Code(await client.PostAsJsonAsync("/api/v1/me/mfa/setup", new { currentPassword = "not the password" }, Ct))).ShouldBe("auth.account_locked");
    }

    [Fact]
    public async Task Challenges_expire_after_ten_minutes()
    {
        var user = await Account(Roles.Learner);
        var (secret, _) = await EnableFromAccount(user);
        var challenge = await Challenge(user, "Verify");

        factory.Time.Advance(MfaPolicy.ChallengeLifetime);

        (await Code(await Verify(challenge, CodeNow(secret)))).ShouldBe("auth.mfa_challenge_ended");
    }

    [Fact]
    public async Task Members_can_turn_it_off_with_a_code()
    {
        var user = await Account(Roles.Learner);
        var (secret, _) = await EnableFromAccount(user);
        var client = Bearer((await Body(await Verify(await Challenge(user, "Verify"), CodeNow(secret)))).GetProperty("accessToken").GetString()!);

        (await client.PostAsJsonAsync("/api/v1/me/mfa/disable", new { code = "000000" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/v1/me/mfa/disable", new { code = CodeNow(secret) }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await SignIn(user)).StatusCode.ShouldBe(HttpStatusCode.OK, "password only again");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).ShouldContain(m => m.Subject == "Two-step verification was turned off");
    }

    [Fact]
    public async Task New_recovery_codes_replace_the_old_ones()
    {
        var user = await Account(Roles.Learner);
        var (secret, old) = await EnableFromAccount(user);
        var client = Bearer((await Body(await Verify(await Challenge(user, "Verify"), CodeNow(secret)))).GetProperty("accessToken").GetString()!);

        var regenerated = await client.PostAsJsonAsync("/api/v1/me/mfa/recovery-codes", new { code = CodeNow(secret) }, Ct);
        var fresh = (await Body(regenerated)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToArray();

        fresh.Length.ShouldBe(10);
        (await Verify(await Challenge(user, "Verify"), old[0])).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Verify(await Challenge(user, "Verify"), fresh[0])).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/me/mfa", Ct)).GetProperty("recoveryCodesLeft").GetInt32().ShouldBe(9);
    }

    // ---- staff: always required ----

    [Fact]
    public async Task Staff_must_set_it_up_before_they_get_a_session()
    {
        var admin = await Account(Roles.Admin);
        var challenge = await Challenge(admin, "Enrol");

        (await Code(await Verify(challenge, "123456"))).ShouldBe("auth.mfa_challenge_ended", "an enrolment challenge can't be used to verify");

        var setup = await Body(await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/mfa/setup", new { challengeToken = challenge }, Ct));
        setup.GetProperty("otpAuthUri").GetString()!.ShouldStartWith("otpauth://totp/Phronesis%20Homeschool");
        var secret = FromBase32(setup.GetProperty("secret").GetString()!);

        var wrong = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/mfa/setup/confirm", new { challengeToken = challenge, code = "000000" }, Ct);
        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var done = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/mfa/setup/confirm", new { challengeToken = challenge, code = CodeNow(secret) }, Ct);
        done.StatusCode.ShouldBe(HttpStatusCode.OK);
        CookieValue(done).ShouldNotBeEmpty();
        var body = await Body(done);
        body.GetProperty("recoveryCodes").GetArrayLength().ShouldBe(10);

        var staff = Bearer(body.GetProperty("accessToken").GetString()!);
        var me = await staff.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct);
        me.GetProperty("surfaces").EnumerateArray().Select(s => s.GetString()).ShouldBe(["staff", "account"]);
        (await staff.GetAsync("/api/v1/admin/roles", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Challenge(admin, "Verify");
    }

    [Fact]
    public async Task Staff_cannot_turn_it_off()
    {
        var admin = await Account(Roles.Admin);
        var challenge = await Challenge(admin, "Enrol");
        var setup = await Body(await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/mfa/setup", new { challengeToken = challenge }, Ct));
        var secret = FromBase32(setup.GetProperty("secret").GetString()!);
        var done = await Body(await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/mfa/setup/confirm", new { challengeToken = challenge, code = CodeNow(secret) }, Ct));

        var refused = await Bearer(done.GetProperty("accessToken").GetString()!).PostAsJsonAsync("/api/v1/me/mfa/disable", new { code = CodeNow(secret) }, Ct);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Code(refused)).ShouldBe("auth.mfa_required_for_staff");
    }

    [Fact]
    public async Task A_staff_role_granted_mid_session_is_withheld_until_two_step_is_set_up()
    {
        var person = await Account(Roles.Learner);
        var signIn = await SignIn(person);
        var cookie = CookieValue(signIn);
        await Grant(person, Roles.Admin);

        var refreshed = await Refresh(cookie);
        var client = Bearer((await Body(refreshed)).GetProperty("accessToken").GetString()!);

        (await client.GetAsync("/api/v1/admin/roles", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var me = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct);
        me.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["learner"]);
        me.GetProperty("surfaces").EnumerateArray().Select(s => s.GetString()).ShouldNotContain("staff");
        me.GetProperty("mfa").GetProperty("staffAccessNeedsSetUp").GetBoolean().ShouldBeTrue();

        var setup = await Body(await client.PostAsJsonAsync("/api/v1/me/mfa/setup", new { currentPassword = Password }, Ct));
        var secret = FromBase32(setup.GetProperty("secret").GetString()!);
        (await client.PostAsJsonAsync("/api/v1/me/mfa/setup/confirm", new { code = CodeNow(secret) }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var upgraded = Bearer((await Body(await Refresh(CookieValue(refreshed)))).GetProperty("accessToken").GetString()!);
        (await upgraded.GetAsync("/api/v1/admin/roles", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await upgraded.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("mfa").GetProperty("staffAccessNeedsSetUp").GetBoolean().ShouldBeFalse();
    }
}
