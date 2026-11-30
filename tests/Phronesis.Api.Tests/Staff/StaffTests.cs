using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Staff;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Testing.Builders;

namespace Phronesis.Api.Tests.Staff;

/// <summary>Staff Console: invitations, roles with separation of duties, suspension and two-step reset.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class StaffTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Password = "a staff member's long password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient _superAdmin = null!;
    private HttpClient _admin = null!;
    private User _adminUser = null!;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database.ExecuteSqlRawAsync(
            "DELETE FROM access.user_roles WHERE role_id = (SELECT id FROM access.roles WHERE key = 'super_admin');", Ct);
        (_superAdmin, _) = await factory.SignInAsAsync(Roles.SuperAdmin);
        (_admin, _adminUser) = await factory.SignInAsAsync(Roles.Admin);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- arrange ----

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private static string NewEmail(string who = "staff") => $"{who}-{Guid.NewGuid():N}@phronesis.test";

    /// <summary>An active account with a password, optionally staff and holding roles.</summary>
    private async Task<User> Person(bool staff, params RoleDefinition[] roles)
    {
        var user = A.User().WithEmail(NewEmail()).WithDisplayName("Wanjiru Kamau").Build();
        await InDb(async db =>
        {
            db.Add(user);
            db.Add(PasswordCredential.Create(user.Id, factory.Services.GetRequiredService<IPasswordHasher>().Hash(Password), factory.Time.GetUtcNow()));
            if (staff)
            {
                db.Add(StaffProfile.Create(user.Id, null, null, null, factory.Time.GetUtcNow()).Value);
            }

            foreach (var role in roles)
            {
                db.Add(RoleAssignment.Create(user.Id, await db.Set<Role>().SingleAsync(r => r.Key == role.Key, Ct), null, factory.Time.GetUtcNow()));
            }

            return await db.SaveChangesAsync(Ct);
        });
        return user;
    }

    private Task<List<string>> RolesOf(Guid userId) =>
        InDb(db => db.Set<RoleAssignment>().Where(a => a.UserId == userId)
            .Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (_, r) => r.Key).OrderBy(k => k).ToListAsync(Ct));

    private Task<int> AuditCount(string action, Guid target) =>
        InDb(db => db.AuditEntries.CountAsync(e => e.Action == action && e.TargetId == target.ToString(), Ct));

    private async Task<HttpClient> SignedIn(string email)
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password = Password }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString());
        return client;
    }

    /// <summary>A session that passed two-step verification, as staff sessions always have (sign-in itself is covered elsewhere).</summary>
    private async Task<HttpClient> StaffSession(User user)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var session = Session.Start(user.Id, RefreshTokens.Hash(RefreshTokens.Generate()), factory.Time.GetUtcNow(), "Tests", null, mfaVerified: true);
        db.Add(session);
        await db.SaveChangesAsync(Ct);
        var grants = await scope.ServiceProvider.GetRequiredService<IAccessGrantsReader>().ForUserAsync(user.Id, includeStaffRoles: true, Ct);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", scope.ServiceProvider.GetRequiredService<IAccessTokenIssuer>().Issue(user.Id, session.Id, grants).Value);
        return client;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static Task<HttpResponseMessage> Invite(HttpClient client, string email, params string[] roles) =>
        client.PostAsJsonAsync("/api/v1/admin/staff/invitations", new { email, displayName = "Otieno Ouma", jobTitle = "Payments officer", roles }, Ct);

    private async Task<string> InvitationToken(string email)
    {
        await factory.DispatchOutboxAsync();
        var message = factory.Emails.To(email)[^1];
        message.Subject.ShouldBe("You're invited to join Phronesis Homeschool staff");
        return Uri.UnescapeDataString(CapturedEmails.LinkIn(message).Query.Split('=', 2)[1]);
    }

    // ---- invitations ----

    [Fact]
    public async Task An_invited_person_sets_their_own_password_then_must_set_up_two_step()
    {
        var finance = (await (await _admin.PostAsJsonAsync("/api/v1/admin/departments", new { name = $"Finance {Guid.NewGuid():N}" }, Ct)).Content
            .ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        var email = NewEmail("otieno");

        var invited = await _admin.PostAsJsonAsync("/api/v1/admin/staff/invitations",
            new { email, displayName = "Otieno Ouma", departmentId = finance, jobTitle = "Payments officer", roles = new[] { "finance_admin" } }, Ct);

        invited.StatusCode.ShouldBe(HttpStatusCode.Created);
        var token = await InvitationToken(email);
        var message = factory.Emails.To(email).Single();
        message.TextBody.ShouldContain("Finance Admin");
        message.TextBody.ShouldNotContain(Password);
        CapturedEmails.LinkIn(message).GetLeftPart(UriPartial.Path).ShouldBe($"{ApiFactory.WebOrigin}/accept-invitation");

        var preview = await Body(await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/invitation", new { token }, Ct));
        preview.GetProperty("email").GetString().ShouldBe(email);
        preview.GetProperty("roles")[0].GetString().ShouldBe("Finance Admin");

        var weak = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/invitation/accept", new { token, password = ApiFactory.KnownBreachedPasswords.Breached }, Ct);
        weak.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "the password policy applies, and the link still works afterwards");

        var accepted = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/invitation/accept", new { token, password = Password }, Ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);

        var user = await InDb(db => db.Set<User>().SingleAsync(u => u.NormalizedEmail == email, Ct));
        user.Status.ShouldBe(AccountStatus.Active);
        (await RolesOf(user.Id)).ShouldBe(["finance_admin"]);
        var profile = await InDb(db => db.Set<StaffProfile>().SingleAsync(p => p.UserId == user.Id, Ct));
        profile.DepartmentId.ShouldBe(finance);
        profile.JobTitle.ShouldBe("Payments officer");
        profile.InvitedBy.ShouldBe(_adminUser.Id);

        var signIn = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password = Password }, Ct);
        signIn.StatusCode.ShouldBe(HttpStatusCode.Accepted, "staff set up two-step verification before any session");
        (await Body(signIn)).GetProperty("purpose").GetString().ShouldBe("Enrol");

        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/invitation/accept", new { token, password = Password }, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.UnprocessableEntity, "invitations work once");
        (await InDb(db => db.AuditEntries.CountAsync(e => e.Action == "staff.invitation_accepted" && e.TargetId == user.Id.ToString(), Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task Sending_again_replaces_the_link_and_withdrawing_stops_it()
    {
        var email = NewEmail();
        var id = (await Body(await Invite(_admin, email, "support_agent"))).GetProperty("id").GetGuid();
        var first = await InvitationToken(email);

        (await _admin.PostAsync($"/api/v1/admin/staff/invitations/{id}/resend", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var second = await InvitationToken(email);
        second.ShouldNotBe(first);
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/invitation", new { token = first }, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.UnprocessableEntity);

        (await _admin.PostAsync($"/api/v1/admin/staff/invitations/{id}/revoke", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/invitation", new { token = second }, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.UnprocessableEntity);

        var listed = (await _admin.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/staff/invitations", Ct))!.Single(i => i.GetProperty("id").GetGuid() == id);
        listed.GetProperty("status").GetString().ShouldBe("Revoked");
    }

    [Fact]
    public async Task Invitations_respect_separation_of_duties_and_existing_accounts()
    {
        (await Code(await Invite(_admin, NewEmail(), "admin"))).ShouldBe("staff.super_admin_only");
        (await Invite(_superAdmin, NewEmail(), "super_admin")).StatusCode.ShouldBe(HttpStatusCode.BadRequest, "nobody becomes Super Admin by invitation");
        (await Invite(_admin, NewEmail(), "learner")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Invite(_superAdmin, NewEmail(), "admin")).StatusCode.ShouldBe(HttpStatusCode.Created);

        var member = await Person(staff: false, Roles.Guardian);
        (await Code(await Invite(_admin, member.Email, "support_agent"))).ShouldBe("staff.email_has_account");

        var email = NewEmail();
        (await Invite(_admin, email, "support_agent")).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Code(await Invite(_admin, email.ToUpperInvariant(), "support_agent"))).ShouldBe("staff.invitation_pending");
    }

    // ---- roles ----

    [Fact]
    public async Task Role_changes_are_audited_and_removal_signs_the_person_out()
    {
        var person = await Person(staff: true, Roles.SupportAgent);
        var session = await StaffSession(person);
        (await session.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await _admin.PostAsJsonAsync($"/api/v1/admin/users/{person.Id}/roles", new { role = "content_manager" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RolesOf(person.Id)).ShouldBe(["content_manager", "support_agent"]);

        (await _admin.DeleteAsync($"/api/v1/admin/users/{person.Id}/roles/support_agent", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RolesOf(person.Id)).ShouldBe(["content_manager"]);
        (await session.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await AuditCount("roles.assign", person.Id)).ShouldBe(1);
        (await AuditCount("roles.remove", person.Id)).ShouldBe(1);
        var events = await InDb(db => db.Set<SecurityEvent>().Where(e => e.UserId == person.Id).Select(e => e.Type).ToListAsync(Ct));
        events.ShouldContain(SecurityEventTypes.RoleGranted);
        events.ShouldContain(SecurityEventTypes.RoleRemoved);
    }

    [Fact]
    public async Task Admins_cannot_give_privileged_roles_change_themselves_or_touch_admins()
    {
        var person = await Person(staff: true, Roles.SupportAgent);
        var otherAdmin = await Person(staff: true, Roles.Admin);
        var member = await Person(staff: false, Roles.Learner);

        (await Code(await _admin.PostAsJsonAsync($"/api/v1/admin/users/{person.Id}/roles", new { role = "admin" }, Ct))).ShouldBe("staff.super_admin_only");
        (await Code(await _admin.PostAsJsonAsync($"/api/v1/admin/users/{_adminUser.Id}/roles", new { role = "support_agent" }, Ct))).ShouldBe("staff.self_change");
        (await Code(await _admin.DeleteAsync($"/api/v1/admin/users/{otherAdmin.Id}/roles/admin", Ct))).ShouldBe("staff.super_admin_only");
        (await Code(await _admin.PostAsJsonAsync($"/api/v1/admin/users/{otherAdmin.Id}/suspend", new { reason = "Left" }, Ct))).ShouldBe("staff.super_admin_only");
        (await Code(await _admin.PostAsJsonAsync($"/api/v1/admin/users/{member.Id}/roles", new { role = "support_agent" }, Ct))).ShouldBe("staff.not_staff_member");
        (await _admin.PostAsJsonAsync($"/api/v1/admin/users/{person.Id}/roles", new { role = "teacher" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await _superAdmin.PostAsJsonAsync($"/api/v1/admin/users/{person.Id}/roles", new { role = "admin" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task There_can_be_at_most_two_super_admins()
    {
        var second = await Person(staff: true);
        var third = await Person(staff: true);

        (await _superAdmin.PostAsJsonAsync($"/api/v1/admin/users/{second.Id}/roles", new { role = "super_admin" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Code(await _superAdmin.PostAsJsonAsync($"/api/v1/admin/users/{third.Id}/roles", new { role = "super_admin" }, Ct))).ShouldBe("staff.role_limit_reached");

        await InDb(db => db.Database.ExecuteSqlRawAsync(
            "DELETE FROM access.user_roles WHERE role_id = (SELECT id FROM access.roles WHERE key = 'super_admin') AND user_id <> {0};", [second.Id], Ct));
    }

    // ---- status and two-step ----

    [Fact]
    public async Task Suspending_signs_the_person_out_and_reactivating_lets_them_back()
    {
        var person = await Person(staff: false, Roles.Learner);
        var session = await SignedIn(person.Email);

        (await _admin.PostAsJsonAsync($"/api/v1/admin/users/{person.Id}/suspend", new { reason = " " }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _admin.PostAsJsonAsync($"/api/v1/admin/users/{person.Id}/suspend", new { reason = "Shared their account" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await session.GetAsync("/api/v1/auth/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Code(await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email = person.Email, password = Password }, Ct))).ShouldBe("auth.account_suspended");
        var detail = await _admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/users/{person.Id}", Ct);
        detail.GetProperty("status").GetString().ShouldBe("Suspended");
        detail.GetProperty("statusReason").GetString().ShouldBe("Shared their account");
        detail.GetProperty("actions").GetProperty("canReactivate").GetBoolean().ShouldBeTrue();

        (await _admin.PostAsync($"/api/v1/admin/users/{person.Id}/reactivate", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await SignedIn(person.Email);
        (await AuditCount("users.suspend", person.Id)).ShouldBe(1);
        (await AuditCount("users.reactivate", person.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_super_admin_can_reset_someones_two_step_and_they_are_told()
    {
        var person = await Person(staff: true, Roles.SupportAgent);
        await InDb(db =>
        {
            var authenticator = Authenticator.Start(person.Id, "v1.secret", factory.Time.GetUtcNow());
            authenticator.Confirm(1, [], factory.Time.GetUtcNow());
            db.Add(authenticator);
            return db.SaveChangesAsync(Ct);
        });

        (await _admin.PostAsync($"/api/v1/admin/users/{person.Id}/two-step/reset", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, "Super Admins only");
        (await _superAdmin.PostAsync($"/api/v1/admin/users/{person.Id}/two-step/reset", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await InDb(db => db.Set<Authenticator>().AnyAsync(a => a.UserId == person.Id, Ct))).ShouldBeFalse();
        (await Code(await _superAdmin.PostAsync($"/api/v1/admin/users/{person.Id}/two-step/reset", null, Ct))).ShouldBe("users.no_two_step");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(person.Email).ShouldContain(m => m.Subject == "Your two-step verification was reset");
        (await AuditCount("security.reset_mfa", person.Id)).ShouldBe(1);
    }

    // ---- lists ----

    [Fact]
    public async Task People_can_be_found_by_name_or_email_and_filtered()
    {
        var person = await Person(staff: true, Roles.ContentManager);
        var token = person.Email.Split('@')[0];

        var found = await _admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/users?search={token}&staff=true", Ct);
        var item = found.GetProperty("data").EnumerateArray().ShouldHaveSingleItem();
        item.GetProperty("id").GetGuid().ShouldBe(person.Id);
        item.GetProperty("isStaff").GetBoolean().ShouldBeTrue();
        item.GetProperty("roles")[0].GetString().ShouldBe("content_manager");
        found.GetProperty("meta").GetProperty("pagination").GetProperty("totalItems").GetInt64().ShouldBe(1);

        (await _admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/users?search={token}&staff=false", Ct))
            .GetProperty("data").GetArrayLength().ShouldBe(0);
        (await _admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/users?search={token}&status=Suspended", Ct))
            .GetProperty("data").GetArrayLength().ShouldBe(0);
        (await _admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/users?search=%25", Ct))
            .GetProperty("data").GetArrayLength().ShouldBe(0, "a % in the search is a literal character, not a wildcard");

        var staff = await _admin.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/staff", Ct);
        staff!.ShouldContain(s => s.GetProperty("userId").GetGuid() == person.Id);
    }

    [Fact]
    public async Task Department_names_are_unique_regardless_of_letter_case()
    {
        var name = $"Academic {Guid.NewGuid():N}";
        (await _admin.PostAsJsonAsync("/api/v1/admin/departments", new { name }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await _admin.PostAsJsonAsync("/api/v1/admin/departments", new { name = name.ToUpperInvariant() }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Security_events_can_be_read_for_one_person_and_filtered_by_type()
    {
        var person = await Person(staff: false, Roles.Learner);
        await SignedIn(person.Email);
        (await _admin.PostAsJsonAsync($"/api/v1/admin/users/{person.Id}/suspend", new { reason = "Testing" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var all = await _admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/security-events?userId={person.Id}", Ct);
        var types = all.GetProperty("data").EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
        types[0].ShouldBe(SecurityEventTypes.AccountSuspended, "newest first");
        types.ShouldContain(SecurityEventTypes.SignInSucceeded);
        all.GetProperty("data")[0].GetProperty("userName").GetString().ShouldBe("Wanjiru Kamau");

        var signIns = await _admin.GetFromJsonAsync<JsonElement>(
            $"/api/v1/admin/security-events?userId={person.Id}&type={SecurityEventTypes.SignInSucceeded}", Ct);
        signIns.GetProperty("data").EnumerateArray().ShouldAllBe(e => e.GetProperty("type").GetString() == SecurityEventTypes.SignInSucceeded);
        (await _admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/security-events?userId={person.Id}&type=no.such_type", Ct))
            .GetProperty("data").GetArrayLength().ShouldBe(0);

        (await _admin.GetFromJsonAsync<string[]>("/api/v1/admin/security-events/types", Ct))!.ShouldContain(SecurityEventTypes.RoleGranted);
    }
}
