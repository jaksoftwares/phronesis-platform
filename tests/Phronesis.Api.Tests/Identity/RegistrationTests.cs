using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Access;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Identity;

[Collection(nameof(SharedDatabase))]
public sealed class RegistrationTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Password = "a sentence I will remember";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient _superAdmin = null!;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM compliance.agreement_acceptances; DELETE FROM compliance.legal_documents; DELETE FROM outbox.messages; DELETE FROM audit.entries;", Ct);
        await SetRegistrationReleased(true);
        (_superAdmin, _) = await factory.SignInAsAsync(Roles.SuperAdmin);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- arrange ----

    private async Task SetRegistrationReleased(bool enabled)
    {
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = 'registration'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private Task<HttpResponseMessage> Publish(string kind, string title, string body, string? changeSummary = null) =>
        _superAdmin.PostAsJsonAsync("/api/v1/admin/legal-documents", new { kind, title, body, changeSummary }, Ct);

    private async Task PublishBoth()
    {
        (await Publish("Terms", "Terms of use", "## 1. Using Phronesis\n\nBe kind.")).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Publish("Privacy", "Privacy notice", "## What we collect\n\nYour name and email.")).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    private static string NewEmail() => $"learner-{Guid.NewGuid():N}@example.co.ke";

    // ---- act ----

    private Task<HttpResponseMessage> Register(string email, string accountType = "Learner", int terms = 1, int privacy = 1, string password = Password) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/register", new
        {
            accountType,
            displayName = "Wanjiru Kamau",
            email,
            password,
            termsVersion = terms,
            privacyVersion = privacy,
        }, Ct);

    private Task<HttpResponseMessage> SignIn(string email) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password = Password }, Ct);

    private Task<HttpResponseMessage> Verify(string token) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/verify-email", new { token }, Ct);

    private Task<HttpResponseMessage> Resend(string email) =>
        factory.CreateClient().PostAsJsonAsync("/api/v1/auth/verify-email/resend", new { email }, Ct);

    private static string TokenFrom(Uri link) =>
        Uri.UnescapeDataString(link.Query.Split('=', 2)[1]);

    private async Task<string> LatestVerificationToken(string email)
    {
        await factory.DispatchOutboxAsync();
        var message = factory.Emails.To(email).Last(m => m.Subject == "Confirm your email address");
        return TokenFrom(CapturedEmails.LinkIn(message));
    }

    private static async Task<string> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString()!;

    // ---- release and readiness ----

    [Fact]
    public async Task Sign_up_does_not_exist_until_the_module_is_released()
    {
        await PublishBoth();
        await SetRegistrationReleased(false);

        (await Register(NewEmail())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Sign_up_stays_closed_until_terms_and_privacy_are_published()
    {
        var response = await Register(NewEmail());

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Code(response)).ShouldBe("identity.registration_not_open");

        (await Publish("Terms", "Terms of use", "Text.")).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Code(await Register(NewEmail()))).ShouldBe("identity.registration_not_open");
    }

    // ---- the journey ----

    [Fact]
    public async Task A_learner_signs_up_confirms_their_email_and_signs_in()
    {
        await PublishBoth();
        var email = NewEmail();

        var registered = await Register(email);

        registered.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await registered.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("email").GetString().ShouldBe(email);
        var user = await InDb(db => db.Set<User>().SingleAsync(u => u.NormalizedEmail == email, Ct));
        user.Status.ShouldBe(AccountStatus.PendingVerification);
        (await InDb(db => db.Set<AgreementAcceptance>().Where(a => a.UserId == user.Id).Select(a => a.Kind + " v" + a.Version).ToListAsync(Ct)))
            .Order().ShouldBe(["Privacy v1", "Terms v1"]);
        (await InDb(db => db.Set<RoleAssignment>().Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (a, r) => new { a.UserId, r.Key })
            .Where(x => x.UserId == user.Id).Select(x => x.Key).ToListAsync(Ct))).ShouldBe(["learner"]);

        (await Code(await SignIn(email))).ShouldBe("auth.email_not_verified");

        var token = await LatestVerificationToken(email);
        var stored = await InDb(db => db.Set<VerificationToken>().SingleAsync(t => t.UserId == user.Id, Ct));
        stored.TokenHash.ShouldNotBe(token, "only the hash is stored");
        (await InDb(db => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM outbox.messages WHERE payload::text LIKE {"%" + token + "%"}").SingleAsync(Ct)))
            .ShouldBe(0, "the outbox never holds the link");

        (await Verify(token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var signIn = await SignIn(email);
        signIn.StatusCode.ShouldBe(HttpStatusCode.OK);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await signIn.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString());
        var me = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct);
        me.GetProperty("surfaces").EnumerateArray().Select(s => s.GetString()).ShouldBe(["learn", "account"]);
        me.GetProperty("pendingAgreements").GetArrayLength().ShouldBe(0);

        var reused = await Verify(token);
        reused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await Code(reused)).ShouldBe("identity.verification_link_invalid");
    }

    [Fact]
    public async Task The_verification_email_is_branded_and_links_to_the_web_app()
    {
        await PublishBoth();
        var email = NewEmail();
        await Register(email);
        await factory.DispatchOutboxAsync();

        var message = factory.Emails.To(email).ShouldHaveSingleItem();
        message.To.DisplayName.ShouldBe("Wanjiru Kamau");
        message.HtmlBody.ShouldContain("Hello Wanjiru Kamau,");
        message.TextBody.ShouldContain("expires in 24 hours");
        var link = CapturedEmails.LinkIn(message);
        link.GetLeftPart(UriPartial.Path).ShouldBe($"{ApiFactory.WebOrigin}/verify-email");
    }

    [Fact]
    public async Task A_guardian_account_gets_the_family_surface()
    {
        await PublishBoth();
        var email = NewEmail();
        await Register(email, accountType: "Guardian");
        (await Verify(await LatestVerificationToken(email))).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var user = await InDb(db => db.Set<User>().SingleAsync(u => u.NormalizedEmail == email, Ct));
        (await InDb(db => db.Set<RoleAssignment>().Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (a, r) => new { a.UserId, r.Key })
            .Where(x => x.UserId == user.Id).Select(x => x.Key).ToListAsync(Ct))).ShouldBe(["guardian"]);
    }

    [Fact]
    public async Task Teacher_sign_up_opens_only_with_teacher_applications()
    {
        await PublishBoth();
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = false WHERE key = 'teacher-applications'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        var closed = NewEmail();
        (await Code(await Register(closed, accountType: "Teacher"))).ShouldBe("identity.teacher_registration_not_open");
        (await InDb(db => db.Set<User>().AnyAsync(u => u.NormalizedEmail == closed, Ct))).ShouldBeFalse();

        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'teacher-applications'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        try
        {
            var email = NewEmail();
            (await Register(email, accountType: "Teacher")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var user = await InDb(db => db.Set<User>().SingleAsync(u => u.NormalizedEmail == email, Ct));
            (await InDb(db => db.Set<RoleAssignment>().Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (a, r) => new { a.UserId, r.Key })
                .Where(x => x.UserId == user.Id).Select(x => x.Key).ToListAsync(Ct))).ShouldBe(["teacher"]);
        }
        finally
        {
            await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = false WHERE key = 'teacher-applications'", Ct));
            factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        }
    }

    [Fact]
    public async Task Buyer_sign_up_opens_only_with_the_exam_papers_store()
    {
        await PublishBoth();
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = false WHERE key = 'exam-store'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        var closed = NewEmail();
        (await Code(await Register(closed, accountType: "Buyer"))).ShouldBe("identity.buyer_registration_not_open");
        (await InDb(db => db.Set<User>().AnyAsync(u => u.NormalizedEmail == closed, Ct))).ShouldBeFalse();

        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'exam-store'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        try
        {
            var email = NewEmail();
            (await Register(email, accountType: "Buyer")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var user = await InDb(db => db.Set<User>().SingleAsync(u => u.NormalizedEmail == email, Ct));
            (await InDb(db => db.Set<RoleAssignment>().Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (a, r) => new { a.UserId, r.Key })
                .Where(x => x.UserId == user.Id).Select(x => x.Key).ToListAsync(Ct))).ShouldBe(["buyer"]);
        }
        finally
        {
            await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = false WHERE key = 'exam-store'", Ct));
            factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        }
    }

    [Fact]
    public async Task Sign_up_refuses_breached_and_personal_passwords_before_looking_up_the_address()
    {
        await PublishBoth();
        var email = NewEmail();
        await Register(email);
        await factory.DispatchOutboxAsync();

        foreach (var address in new[] { email, NewEmail() })
        {
            var breached = await Register(address, password: ApiFactory.KnownBreachedPasswords.Breached);
            breached.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "same answer for registered and new addresses");
            (await breached.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("password")[0].GetString()
                .ShouldBe(Phronesis.Application.Identity.PasswordPolicy.BreachedMessage);
        }

        (await Register(NewEmail(), password: "Wanjiru Kamau")).StatusCode.ShouldBe(HttpStatusCode.BadRequest, "the name is not a password");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(email).Count.ShouldBe(1, "a refused attempt sends nothing");
    }

    // ---- no account enumeration ----

    [Fact]
    public async Task Signing_up_with_a_registered_address_looks_the_same_but_only_emails_the_owner()
    {
        await PublishBoth();
        var email = NewEmail();
        await Register(email);
        (await Verify(await LatestVerificationToken(email))).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var again = await Register(email.ToUpperInvariant());

        again.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await InDb(db => db.Set<User>().CountAsync(u => u.NormalizedEmail == email, Ct))).ShouldBe(1);
        await factory.DispatchOutboxAsync();
        factory.Emails.To(email).Select(m => m.Subject).ShouldBe(["Confirm your email address", "Someone tried to sign up with your email address"]);
    }

    [Fact]
    public async Task Signing_up_again_before_confirming_sends_a_fresh_link_and_withdraws_the_old_one()
    {
        await PublishBoth();
        var email = NewEmail();
        await Register(email);
        var first = await LatestVerificationToken(email);

        await Register(email);
        var second = await LatestVerificationToken(email);

        second.ShouldNotBe(first);
        (await Code(await Verify(first))).ShouldBe("identity.verification_link_invalid");
        (await Verify(second)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Resending_never_reveals_whether_an_address_has_an_account()
    {
        var unknown = await Resend($"nobody-{Guid.NewGuid():N}@example.test");

        unknown.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await factory.DispatchOutboxAsync();
        factory.Emails.Sent.ShouldNotContain(m => m.To.Address.StartsWith("nobody-", StringComparison.Ordinal));
    }

    // ---- link lifetime ----

    [Fact]
    public async Task Links_expire_after_a_day_and_a_new_one_can_be_requested()
    {
        await PublishBoth();
        var email = NewEmail();
        await Register(email);
        var expired = await LatestVerificationToken(email);

        factory.Time.Advance(VerificationPolicy.EmailVerificationLifetime + TimeSpan.FromMinutes(1));
        (await Code(await Verify(expired))).ShouldBe("identity.verification_link_invalid");

        (await Resend(email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Verify(await LatestVerificationToken(email))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Resends_are_limited_to_one_a_minute()
    {
        await PublishBoth();
        var email = NewEmail();
        await Register(email);
        await factory.DispatchOutboxAsync();

        await Resend(email);
        await Resend(email);
        await factory.DispatchOutboxAsync();
        factory.Emails.To(email).Count.ShouldBe(1);

        factory.Time.Advance(VerificationPolicy.ResendInterval);
        await Resend(email);
        await factory.DispatchOutboxAsync();
        factory.Emails.To(email).Count.ShouldBe(2);
    }

    // ---- agreements ----

    [Fact]
    public async Task Sign_up_against_an_outdated_version_is_refused_and_creates_nothing()
    {
        await PublishBoth();
        (await Publish("Terms", "Terms of use", "## 1. Using Phronesis\n\nBe kind and honest.", "Added honesty.")).StatusCode.ShouldBe(HttpStatusCode.Created);
        var email = NewEmail();

        var response = await Register(email, terms: 1);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("agreements", out _).ShouldBeTrue();
        (await InDb(db => db.Set<User>().AnyAsync(u => u.NormalizedEmail == email, Ct))).ShouldBeFalse();
        (await Register(email, terms: 2)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task A_new_version_is_pending_for_everyone_until_they_accept_it()
    {
        await PublishBoth();
        var (client, user) = await factory.SignInAsAsync(Roles.Learner);
        (await client.PostAsJsonAsync("/api/v1/me/agreements", new { agreements = new[] { new { kind = "Terms", version = 1 }, new { kind = "Privacy", version = 1 } } }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("pendingAgreements").GetArrayLength().ShouldBe(0);

        await Publish("Privacy", "Privacy notice", "## What we collect\n\nYour name, email and county.", "We now record your county.");

        var pending = (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("pendingAgreements");
        pending.GetArrayLength().ShouldBe(1);
        pending[0].GetProperty("kind").GetString().ShouldBe("Privacy");
        pending[0].GetProperty("version").GetInt32().ShouldBe(2);
        pending[0].GetProperty("changeSummary").GetString().ShouldBe("We now record your county.");

        var stale = await client.PostAsJsonAsync("/api/v1/me/agreements", new { agreements = new[] { new { kind = "Terms", version = 1 }, new { kind = "Privacy", version = 1 } } }, Ct);
        stale.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await client.PostAsJsonAsync("/api/v1/me/agreements", new { agreements = Array.Empty<object>() }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest, "the pending privacy notice must be accepted");
        (await client.PostAsJsonAsync("/api/v1/me/agreements", new { agreements = new[] { new { kind = "Privacy", version = 2 } } }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("pendingAgreements").GetArrayLength().ShouldBe(0);
        (await InDb(db => db.Set<AgreementAcceptance>().CountAsync(a => a.UserId == user.Id, Ct))).ShouldBe(3, "every accepted version is kept");
    }

    [Fact]
    public async Task Published_documents_are_public_and_versions_are_audited()
    {
        (await factory.CreateClient().GetAsync("/api/v1/legal/terms", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await PublishBoth();

        var terms = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/legal/terms", Ct);
        terms.GetProperty("version").GetInt32().ShouldBe(1);
        terms.GetProperty("body").GetString().ShouldStartWith("## 1. Using Phronesis");
        (await factory.CreateClient().GetAsync("/api/v1/legal/unknown", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var list = await _superAdmin.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/legal-documents", Ct);
        list!.Length.ShouldBe(2);
        (await InDb(db => db.AuditEntries.CountAsync(e => e.Action == "legal.publish" && e.TargetId == "terms/v1", Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task Policies_are_listed_once_published_and_no_one_is_asked_to_accept_them()
    {
        var anyone = factory.CreateClient();
        (await anyone.GetFromJsonAsync<JsonElement[]>("/api/v1/legal", Ct))!.ShouldBeEmpty();
        await PublishBoth();
        foreach (var (kind, slug) in new[] { ("Refunds", "refunds"), ("Safeguarding", "safeguarding"), ("ExamLicence", "exam-licence"), ("Cookies", "cookies") })
        {
            (await anyone.GetAsync($"/api/v1/legal/{slug}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Publish(kind, kind, $"Text of {slug}.")).StatusCode.ShouldBe(HttpStatusCode.Created);
            (await anyone.GetFromJsonAsync<JsonElement>($"/api/v1/legal/{slug}", Ct)).GetProperty("body").GetString().ShouldBe($"Text of {slug}.");
        }

        (await Publish("Refunds", "Refund policy", "New text.", "Clearer dates.")).StatusCode.ShouldBe(HttpStatusCode.Created);

        var listed = await anyone.GetFromJsonAsync<JsonElement[]>("/api/v1/legal", Ct);
        listed!.Select(d => (d.GetProperty("kind").GetString(), d.GetProperty("version").GetInt32()))
            .ShouldBe([("Terms", 1), ("Privacy", 1), ("Refunds", 2), ("Safeguarding", 1), ("ExamLicence", 1), ("Cookies", 1)]);
        listed!.Any(d => d.TryGetProperty("body", out _)).ShouldBeFalse();

        var pending = (await _superAdmin.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("pendingAgreements");
        pending.EnumerateArray().Select(p => p.GetProperty("kind").GetString()).ShouldBe(["Terms", "Privacy"]);
    }

    [Fact]
    public async Task A_new_version_must_say_what_changed_and_actually_change()
    {
        await PublishBoth();

        var noSummary = await Publish("Terms", "Terms of use", "New text.");
        (await noSummary.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("changeSummary", out _).ShouldBeTrue();

        var unchanged = await Publish("Terms", "Terms of use", "## 1. Using Phronesis\n\nBe kind.", "Nothing really.");
        (await unchanged.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("body")[0].GetString()
            .ShouldBe("This is the same as the current version.");
    }
}
