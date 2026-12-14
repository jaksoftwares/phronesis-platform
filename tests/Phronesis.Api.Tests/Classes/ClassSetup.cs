using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Classes;

/// <summary>Setting the scene for class tests: the module released, teachers, licences, credits and learners.</summary>
internal static class ClassSetup
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task ReleaseAsync(IdentityFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'classes'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    /// <summary>
    /// A teacher approved for Grade 7 mathematics: active (verified, agreement accepted, fee paid) unless
    /// <paramref name="active"/> is false, holding a Teacher Arena licence unless <paramref name="licensed"/> is false.
    /// </summary>
    public static async Task<(HttpClient Client, User User)> TeacherAsync(IdentityFactory factory, bool active = true, bool licensed = true)
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var now = DateTimeOffset.UtcNow;
        var profile = TeacherProfile.Start(user.Id);
        profile.SetCompetences([new TeacherCompetence(7, "mathematics")]);
        if (active)
        {
            profile.MarkVerified();
            profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
            profile.RecordOnboardingFee(now);
        }

        db.Add(profile);
        profile.ClearDomainEvents();
        await db.SaveChangesAsync(Ct);
        if (licensed)
        {
            await GrantAsync(factory, user.Id, EntitlementCatalogue.TeacherArena);
        }

        return (client, user);
    }

    public static async Task GrantAsync(IdentityFactory factory, Guid userId, string key, int? quantity = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var grant = Entitlement.Grant(userId, key, quantity, null, DateTimeOffset.UtcNow.AddDays(-1), null, EntitlementSource.Manual, null, "Class tests", null).Value;
        grant.ClearDomainEvents();
        db.Add(grant);
        await db.SaveChangesAsync(Ct);
    }

    public static async Task<int?> CreditsLeftAsync(IdentityFactory factory, Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var grants = await db.Set<Entitlement>().AsNoTracking().Where(e => e.UserId == userId && e.Key == EntitlementCatalogue.SessionCredits).ToListAsync(Ct);
        return grants.Sum(e => e.Remaining);
    }

    /// <summary>A Grade <paramref name="grade"/> learner and a guardian linked to them.</summary>
    public static async Task<(HttpClient Learner, User LearnerUser, Guid LearnerId, HttpClient Guardian, User GuardianUser)> FamilyAsync(IdentityFactory factory, int grade = 7)
    {
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (guardian, guardianUser) = await factory.SignInAsAsync(Roles.Guardian);
        var profile = LearnerProfile.Create(learnerUser.Id, $"PH26-{RandomNumberGenerator.GetInt32(100000, 999999)}", new DateOnly(2013, 5, 4), grade, 47,
            ["mathematics"], DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow)).Value;
        profile.ClearDomainEvents();
        var link = GuardianLink.InviteGuardian(profile.Id, $"g{Guid.NewGuid():N}@example.test", DateTimeOffset.UtcNow);
        link.AcceptAsGuardian(guardianUser.Id, Relationship.Mother, true, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
        link.ClearDomainEvents();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        db.Add(profile);
        db.Add(link);
        await db.SaveChangesAsync(Ct);
        return (learner, learnerUser, profile.Id, guardian, guardianUser);
    }
}
