using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Testing.Builders;

namespace Phronesis.Api.Tests;

/// <summary>Roles and permissions seeded from code, as stored and as served to the Staff Console.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AccessTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM people.teacher_documents; DELETE FROM people.teacher_application_notes; DELETE FROM people.teacher_application_history; DELETE FROM people.teacher_applications; DELETE FROM people.teachers; DELETE FROM people.guardian_links; DELETE FROM people.learners; DELETE FROM people.guardians; DELETE FROM org.staff_invitations; DELETE FROM org.staff_profiles; DELETE FROM org.departments; DELETE FROM identity.recovery_codes; DELETE FROM identity.authenticators; DELETE FROM identity.mfa_challenges; DELETE FROM compliance.agreement_acceptances; DELETE FROM compliance.legal_documents; DELETE FROM identity.verification_tokens; DELETE FROM access.user_roles; DELETE FROM identity.session_retired_tokens; DELETE FROM identity.sessions; DELETE FROM identity.password_credentials; DELETE FROM identity.security_events; DELETE FROM safeguarding.restrictions; DELETE FROM safeguarding.teacher_blocks; DELETE FROM safeguarding.concern_records; DELETE FROM safeguarding.concerns; DELETE FROM support.ticket_messages; DELETE FROM support.tickets; DELETE FROM store.marking_scheme_requests; DELETE FROM store.carts; DELETE FROM store.buyers; DELETE FROM compliance.data_requests; DELETE FROM admin.report_exports; DELETE FROM identity.users; DELETE FROM access.role_permissions; DELETE FROM access.roles; DELETE FROM access.permissions; DELETE FROM audit.entries;", Ct);
        await Seed();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private HttpClient Admin => factory.CreateClientAs(Guid.CreateVersion7(), Roles.Admin);

    private async Task Seed()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    [Fact]
    public async Task Seeding_stores_every_role_with_exactly_its_catalogue_permissions()
    {
        var roles = (await Admin.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/roles", Ct))!;

        roles.Select(r => r.GetProperty("key").GetString()).ShouldBe(Roles.All.Select(r => r.Key));
        foreach (var definition in Roles.All)
        {
            var role = roles.Single(r => r.GetProperty("key").GetString() == definition.Key);
            role.GetProperty("permissions").EnumerateArray().Select(p => p.GetString())
                .ShouldBe(definition.Permissions.Order(StringComparer.Ordinal), definition.Key);
            role.GetProperty("requiresMfa").GetBoolean().ShouldBe(definition.RequiresMfa);
            role.GetProperty("holders").GetInt32().ShouldBe(0);
        }

        var superAdmin = roles.Single(r => r.GetProperty("key").GetString() == "super_admin");
        superAdmin.GetProperty("kind").GetString().ShouldBe("Staff");
        superAdmin.GetProperty("maxHolders").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task Each_role_creation_is_audited_and_seeding_again_records_nothing()
    {
        (await InDb(db => db.AuditEntries.CountAsync(e => e.Action == "access.role_created", Ct))).ShouldBe(Roles.All.Count);

        await Seed();

        (await InDb(db => db.AuditEntries.CountAsync(Ct))).ShouldBe(Roles.All.Count);
    }

    [Fact]
    public async Task Drift_in_the_database_is_corrected_from_code_and_audited()
    {
        await InDb(db => db.Database.ExecuteSqlRawAsync(
            "DELETE FROM access.role_permissions rp USING access.roles r WHERE rp.role_id = r.id AND r.key = 'admin'", Ct));
        await InDb(db => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO access.permissions (code, module, description) VALUES ('legacy.export', 'legacy', 'Old.');" +
            "INSERT INTO access.role_permissions (role_id, permission_code) SELECT id, 'legacy.export' FROM access.roles WHERE key = 'learner';", Ct));

        await Seed();

        var admin = await InDb(db => db.Set<Role>().AsNoTracking().SingleAsync(r => r.Key == "admin", Ct));
        admin.Permissions.Select(p => p.PermissionCode).ShouldBe(Roles.Admin.Permissions);
        var learner = await InDb(db => db.Set<Role>().AsNoTracking().SingleAsync(r => r.Key == "learner", Ct));
        learner.Permissions.Select(p => p.PermissionCode).ShouldBe(Roles.Learner.Permissions, "the stray permission is removed");
        (await InDb(db => db.Database.SqlQuery<string>($"SELECT code AS \"Value\" FROM access.permissions").ToListAsync(Ct)))
            .Order(StringComparer.Ordinal).ShouldBe(Permissions.All.Order(StringComparer.Ordinal));

        var audits = await InDb(db => db.AuditEntries.Where(e => e.Action == "access.role_synchronised").OrderBy(e => e.TargetId).ToListAsync(Ct));
        audits.Select(a => a.TargetId).ShouldBe(["admin", "learner"]);
        JsonDocument.Parse(audits[1].Before!).RootElement.GetProperty("permissions").EnumerateArray().Select(p => p.GetString())
            .ShouldContain("legacy.export");
    }

    [Fact]
    public async Task Holder_counts_reflect_role_assignments()
    {
        var people = Enumerable.Range(0, 3).Select(_ => A.User().Build()).ToList();
        await InDb(async db =>
        {
            var admin = await db.Set<Role>().SingleAsync(r => r.Key == "admin", Ct);
            var learner = await db.Set<Role>().SingleAsync(r => r.Key == "learner", Ct);
            db.AddRange(people);
            db.AddRange(people.Select(p => RoleAssignment.Create(p.Id, learner, null, UserBuilder.DefaultTime)));
            db.Add(RoleAssignment.Create(people[0].Id, admin, null, UserBuilder.DefaultTime));
            return await db.SaveChangesAsync(Ct);
        });

        var roles = (await Admin.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/roles", Ct))!;
        int Holders(string key) => roles.Single(r => r.GetProperty("key").GetString() == key).GetProperty("holders").GetInt32();

        (Holders("learner"), Holders("admin"), Holders("guardian")).ShouldBe((3, 1, 0));
    }

    [Fact]
    public async Task A_person_holds_a_role_at_most_once()
    {
        var person = A.User().Build();
        var ex = await Should.ThrowAsync<DbUpdateException>(() => InDb(async db =>
        {
            var learner = await db.Set<Role>().SingleAsync(r => r.Key == "learner", Ct);
            db.Add(person);
            db.Add(RoleAssignment.Create(person.Id, learner, null, UserBuilder.DefaultTime));
            db.Add(RoleAssignment.Create(person.Id, learner, null, UserBuilder.DefaultTime));
            return await db.SaveChangesAsync(Ct);
        }));
        ex.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task Email_addresses_are_unique_regardless_of_case()
    {
        await InDb(db =>
        {
            db.Add(A.User().WithEmail("wanjiku@example.co.ke").Build());
            return db.SaveChangesAsync(Ct);
        });

        var ex = await Should.ThrowAsync<DbUpdateException>(() => InDb(db =>
        {
            db.Add(A.User().WithEmail("Wanjiku@Example.co.ke").Build());
            return db.SaveChangesAsync(Ct);
        }));
        ex.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task Account_status_round_trips_as_readable_text()
    {
        var user = A.User().Suspended().Build();
        await InDb(db =>
        {
            db.Add(user);
            return db.SaveChangesAsync(Ct);
        });

        (await InDb(db => db.Database.SqlQuery<string>($"SELECT status AS \"Value\" FROM identity.users WHERE id = {user.Id}").SingleAsync(Ct)))
            .ShouldBe("Suspended");
        var loaded = await InDb(db => db.Set<User>().AsNoTracking().SingleAsync(u => u.Id == user.Id, Ct));
        (loaded.Status, loaded.StatusReason, loaded.CanSignIn).ShouldBe((AccountStatus.Suspended, "Test suspension", false));
    }

    [Fact]
    public async Task The_permission_list_shows_which_roles_grant_each_permission()
    {
        var permissions = (await Admin.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/permissions", Ct))!;

        permissions.Select(p => p.GetProperty("code").GetString()).ShouldBe(Permissions.Catalogue.Select(p => p.Code));
        var rolesView = permissions.Single(p => p.GetProperty("code").GetString() == Permissions.Roles.View);
        rolesView.GetProperty("module").GetString().ShouldBe("roles");
        rolesView.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["super_admin", "admin"]);
    }

    [Fact]
    public async Task People_without_the_permission_cannot_list_roles() =>
        (await factory.CreateClientAs(Guid.CreateVersion7(), Roles.SupportAgent).GetAsync("/api/v1/admin/roles", Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
}
